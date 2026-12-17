using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers.Auth;

namespace PiUnityAgent.Runtime.Host.Assembly;

// P6 §4.11（G11）：加密凭据存储。与 FileCredentialStore 同语义（per-provider 串行 / null=不变 / 原子写回），
// 但每条 Credential 先序列化成 JSON、经宿主 ISecretProtector 加密、再 base64 成外层字符串落盘：
//   {"version":1,"credentials":{"<providerId>":"<base64(UTF8(Protect(credentialJson)))>"}}
// 明文 key 永不出现在 auth.json 里。
// 保护器的两种失败（均不抛，按 ISecretProtector 的约定 = null）：
//   - Protect 返回 null：_credentials 已更新（内存生效），但整次 Persist 直接 return——不写文件、不抛错、旧 auth.json 保持不动；
//   - Unprotect 返回 null：载入时跳过该条（= 该 provider 没有凭据）。
// 构造只读不写：不建目录、不落文件（目录在第一次真正写盘之前才建）。

/// <summary><see cref="CredentialStore"/> 的加密文件实现（<c>&lt;WorkspaceRoot&gt;/auth.json</c>，整条凭据密文落盘）。</summary>
/// <remarks>
/// <para><b>会话语义与 <see cref="InMemoryCredentialStore"/> 一致</b>：per-provider <see cref="SemaphoreSlim"/> 串行、
/// <c>modify</c> 回调在锁外 await、返回 <c>null</c> = 不变更且不写盘。</para>
/// <para><b>写入</b>：<see cref="_ioGate"/> 内逐值 <c>Protect</c> → 序列化 → 写 <c>&lt;path&gt;.tmp</c>（无 BOM UTF-8，
/// <c>Flush(flushToDisk: true)</c>）→ <c>File.Replace</c>（已存在）/ <c>File.Move</c>（首次）；失败删 tmp 后包成
/// <see cref="IOException"/> 上抛。</para>
/// <para><b>为什么外层再 base64 一次</b>：保护器返回的是「可落盘文本」，但可能是任意字符（DPAPI 的 base64、AES 的
/// 版本前缀…）；外层 base64 把任何保护器输出统一成 JSON 字符串的安全子集，文件形状与 <c>FileCredentialStore</c> 的
/// 「credentials 是对象」一致。</para>
/// </remarks>
internal sealed class EncryptedCredentialStore : CredentialStore
{
    private const int FileVersion = 1;

    private readonly string _path;
    private readonly ISecretProtector _protector;
    private readonly object _gate = new();
    private readonly object _ioGate = new();
    private readonly Dictionary<string, Credential> _credentials = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    /// <summary>以 <paramref name="authJsonPath"/> 与宿主保护器构造；文件存在则载入（不建目录、不写文件）。</summary>
    internal EncryptedCredentialStore(string authJsonPath, ISecretProtector protector)
    {
        if (string.IsNullOrWhiteSpace(authJsonPath))
            throw new ArgumentException("Credential store path is required.", nameof(authJsonPath));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _path = Path.GetFullPath(authJsonPath);
        Load();
    }

    /// <inheritdoc />
    public Task<Credential?> ReadAsync(string providerId, AuthOperationOptions? options = null)
    {
        ThrowIfCancelled(options);
        lock (_gate)
        {
            return Task.FromResult<Credential?>(
                _credentials.TryGetValue(providerId, out var credential) ? credential : null);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<CredentialInfo>> ListAsync(AuthOperationOptions? options = null)
    {
        ThrowIfCancelled(options);
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<CredentialInfo>>(
                _credentials.Select(entry => new CredentialInfo(
                    entry.Key,
                    entry.Value is OAuthCredential ? AuthType.OAuth : AuthType.ApiKey)).ToList());
        }
    }

    /// <inheritdoc />
    public async Task<Credential?> ModifyAsync(
        string providerId,
        Func<Credential?, Task<Credential?>> modify,
        AuthOperationOptions? options = null)
    {
        ThrowIfCancelled(options);
        if (modify is null) throw new ArgumentNullException(nameof(modify));

        var gate = LockFor(providerId);
        await gate.WaitAsync(options?.CancellationToken ?? default).ConfigureAwait(false);
        try
        {
            ThrowIfCancelled(options);
            Credential? current;
            lock (_gate) _credentials.TryGetValue(providerId, out current);

            // 回调在 _gate/_ioGate 锁外 await；per-provider 串行由 gate 保证。
            var next = await modify(current).ConfigureAwait(false);
            ThrowIfCancelled(options);
            if (next is null)
            {
                return current;   // 不变更：不写盘
            }

            lock (_gate) _credentials[providerId] = next;
            Persist();            // Protect 返回 null 时内存已生效、不写文件（旧 auth.json 保持不动）
            return next;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string providerId, AuthOperationOptions? options = null)
    {
        ThrowIfCancelled(options);
        var gate = LockFor(providerId);
        await gate.WaitAsync(options?.CancellationToken ?? default).ConfigureAwait(false);
        try
        {
            ThrowIfCancelled(options);
            bool removed;
            lock (_gate) removed = _credentials.Remove(providerId);
            if (removed) Persist();   // 真删了才写盘；不存在的 provider 不写
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim LockFor(string providerId)
    {
        lock (_gate)
        {
            if (!_locks.TryGetValue(providerId, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _locks[providerId] = gate;
            }
            return gate;
        }
    }

    // ---- 启动载入：任何损坏都按「空 / 跳过该条」处理，绝不抛（凭据缺失比启动崩掉好） ----

    private void Load()
    {
        if (!File.Exists(_path)) return;

        string text;
        try
        {
            text = File.ReadAllText(_path);
        }
        catch
        {
            // 读不到（占用 / 权限）→ 当空库继续；构造不抛。
            return;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (Exception ex) when (ex is JsonException || ex is ArgumentException)
        {
            // 非法 JSON / 手改出重复键（ArgumentException）→ 当空继续（构造绝不抛）。
            return;
        }

        try
        {
            if (root is not JsonObject rootObject) return;   // 非对象 → 当空继续
            if (!rootObject.TryGetPropertyValue("credentials", out var credentialsNode) || credentialsNode is null) return;
            if (credentialsNode is not JsonObject credentials) return;

            foreach (var pair in credentials)
            {
                // 每条：外层 base64 解 → Unprotect → JSON 解。任一步失败 / 返回 null → 跳过该条（= 无此凭据）。
                if (pair.Value is not JsonValue value || !value.TryGetValue<string>(out var outer)) continue;

                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(outer);
                }
                catch (FormatException)
                {
                    continue;
                }

                string? protectedText;
                try
                {
                    protectedText = _protector.Unprotect(Encoding.UTF8.GetString(bytes));
                }
                catch
                {
                    // 保护器约定不抛；真抛了也只当「解不开」处理，不拖垮载入。
                    protectedText = null;
                }
                if (protectedText is null) continue;

                Credential? credential;
                try
                {
                    credential = ParseCredential(JsonNode.Parse(protectedText));
                }
                catch (Exception ex) when (ex is JsonException || ex is ArgumentException)
                {
                    continue;
                }
                if (credential is null) continue;   // 未知 type / 坏结构

                _credentials[pair.Key] = credential;
            }
        }
        catch (Exception ex) when (ex is JsonException || ex is ArgumentException)
        {
            // JsonObject 的字典是惰性建的：重复键在第一次取属性 / 枚举时才抛 ArgumentException。
            // 整份当空继续，构造绝不抛（凭据缺失比启动崩掉好）。
            _credentials.Clear();
        }
    }

    // ---- 原子写回：tmp + File.Replace/File.Move；Protect 任一项为 null 则整次不写 ----

    private void Persist()
    {
        // _ioGate 串行化整个「Protect → 序列化 → 落盘」，保证并发 Modify 不同 provider 时最后一次写包含全部已提交变更。
        lock (_ioGate)
        {
            var credentials = new JsonObject();
            lock (_gate)
            {
                foreach (var pair in _credentials)
                {
                    string? protectedText;
                    try
                    {
                        protectedText = _protector.Protect(CredentialToJson(pair.Value).ToJsonString());
                    }
                    catch
                    {
                        // 保护器约定失败 = null（不抛）；抛了也按没有加密能力处理，绝不降级落明文。
                        protectedText = null;
                    }

                    if (protectedText is null)
                    {
                        // 任一待写值 Protect 返回 null → 整次 Persist 直接 return：不写文件、不抛错，旧 auth.json 保持不动。
                        return;
                    }

                    credentials[pair.Key] = Convert.ToBase64String(Encoding.UTF8.GetBytes(protectedText));
                }
            }

            var root = new JsonObject
            {
                ["version"] = FileVersion,
                ["credentials"] = credentials,
            };
            // 紧凑 JSON（非缩进）：断言依赖 "version":1 的键值紧邻形态；密钥本身在密文串里，缩进没有可读性收益。
            var json = root.ToJsonString();

            // 构造不建目录：目录只在第一次真正要写盘之前才建（Protect 为 null 的路径上面已提前 return）。
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var tempPath = _path + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(json);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(_path)) File.Replace(tempPath, _path, destinationBackupFileName: null);
                else File.Move(tempPath, _path);
            }
            catch (Exception cause)
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    // 清理失败让位于原始落盘错误。
                }

                throw new IOException($"Credential store write failed: {_path}", cause);
            }
        }
    }

    // ---- 凭据 <-> JSON（自写，不引用 FileCredentialStore 的私有实现；未知 type / 坏结构返回 null 由调用方跳过） ----

    private static JsonObject CredentialToJson(Credential credential)
    {
        switch (credential)
        {
            case ApiKeyCredential apiKey:
            {
                var entry = new JsonObject { ["type"] = "api_key" };
                if (apiKey.Key is not null) entry["key"] = apiKey.Key;
                if (apiKey.Env is not null)
                {
                    var env = new JsonObject();
                    foreach (var pair in apiKey.Env) env[pair.Key] = pair.Value;
                    entry["env"] = env;
                }
                return entry;
            }
            case OAuthCredential oauth:
            {
                var entry = new JsonObject
                {
                    ["type"] = "oauth",
                    ["refresh"] = oauth.RefreshToken,
                    ["access"] = oauth.AccessToken,
                    ["expires"] = oauth.ExpiresAt,
                };
                if (oauth.Extra is not null)
                {
                    foreach (var pair in oauth.Extra)
                    {
                        if (pair.Key == "extra" || IsOAuthReservedKey(pair.Key)) continue;
                        entry[pair.Key] = pair.Value?.DeepClone();
                    }
                }
                return entry;
            }
            default:
                throw new NotSupportedException(
                    $"Unsupported credential type for persistence: {credential.GetType().Name}");
        }
    }

    private static Credential? ParseCredential(JsonNode? node)
    {
        if (node is not JsonObject entry) return null;
        if (entry["type"] is not JsonValue typeValue || !typeValue.TryGetValue<string>(out var type)) return null;

        switch (type)
        {
            case "api_key":
            {
                string? key = null;
                if (entry.TryGetPropertyValue("key", out var keyNode) && keyNode is not null)
                {
                    if (keyNode is not JsonValue keyValue || !keyValue.TryGetValue<string>(out key)) return null;
                }

                IReadOnlyDictionary<string, string>? env = null;
                if (entry.TryGetPropertyValue("env", out var envNode) && envNode is not null)
                {
                    if (envNode is not JsonObject envObject) return null;
                    var map = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var pair in envObject)
                    {
                        if (pair.Value is not JsonValue value || !value.TryGetValue<string>(out var text)) return null;
                        map[pair.Key] = text;
                    }
                    env = map;
                }

                return new ApiKeyCredential(key) { Env = env };
            }
            case "oauth":
            {
                if (entry["refresh"] is not JsonValue refreshValue || !refreshValue.TryGetValue<string>(out var refresh)) return null;
                if (entry["access"] is not JsonValue accessValue || !accessValue.TryGetValue<string>(out var access)) return null;
                if (entry["expires"] is not JsonValue expiresValue || !expiresValue.TryGetValue<long>(out var expires)) return null;

                var extra = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);

                // 旧版把未知字段嵌在 "extra"：读入时并进平铺结果（与 FileCredentialStore 同口径）。
                if (entry.TryGetPropertyValue("extra", out var legacyNode) && legacyNode is not null)
                {
                    if (legacyNode is not JsonObject legacyObject) return null;
                    foreach (var pair in legacyObject) extra[pair.Key] = pair.Value?.DeepClone();
                }

                foreach (var pair in entry)
                {
                    if (pair.Key == "extra" || IsOAuthReservedKey(pair.Key)) continue;
                    extra[pair.Key] = pair.Value?.DeepClone();
                }

                return new OAuthCredential
                {
                    RefreshToken = refresh,
                    AccessToken = access,
                    ExpiresAt = expires,
                    Extra = extra.Count == 0 ? null : extra,
                };
            }
            default:
                return null;   // 未知 type → 跳过
        }
    }

    private static bool IsOAuthReservedKey(string key)
        => key is "type" or "refresh" or "access" or "expires";

    private static void ThrowIfCancelled(AuthOperationOptions? options)
        => options?.CancellationToken.ThrowIfCancellationRequested();
}
