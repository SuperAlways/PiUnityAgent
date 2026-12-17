using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers.Auth;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

// P6 Task 15：加密凭据（EncryptedCredentialStore）+ SessionHost 默认运行时接线（spec §4.11）。
// T26：直测 auth.json 密文往返（无明文、可读回、List / Delete）+ SessionHost 级跨实例复用。
// T27：无 protector 只内存不落盘；Protect 返回 null 只内存不写盘（旧文件不动）；Unprotect 失败读作缺失。

/// <summary>P6 T26–T27：<see cref="EncryptedCredentialStore"/> 与 <see cref="SessionHost"/> 的默认凭据存储选择。</summary>
public sealed class EncryptedCredentialStoreTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task encrypted_store_roundtrips_through_auth_json_without_plaintext_and_session_reuses_it()
    {
        // ───── 直测：写盘是密文、新实例读回、List / Delete ─────
        using (var dir = new TempWorkspace())
        {
            var path = Path.Combine(dir.Root, "auth.json");
            var p = new TestSecretProtector();
            var s1 = new EncryptedCredentialStore(path, p);

            // 构造不建目录、不写文件。
            Assert.False(File.Exists(path));
            var nestedDir = Path.Combine(dir.Root, "not-created-yet");
            _ = new EncryptedCredentialStore(Path.Combine(nestedDir, "auth.json"), p);
            Assert.False(Directory.Exists(nestedDir));

            await s1.ModifyAsync("deepseek", _ => Task.FromResult<Credential?>(new ApiKeyCredential("sk-secret-123")), null);

            var text = File.ReadAllText(path);
            Assert.DoesNotContain("sk-secret-123", text);
            Assert.Contains("\"version\":1", text);
            Assert.Contains("\"deepseek\"", text);
            var root = Assert.IsType<JsonObject>(JsonNode.Parse(text));
            Assert.Equal(1, root["version"]!.GetValue<int>());
            var credentials = Assert.IsType<JsonObject>(root["credentials"]);
            Assert.Equal(JsonValueKind.String, credentials["deepseek"]!.GetValueKind());   // 值是 string（base64 密文）
            Assert.False(string.IsNullOrEmpty(credentials["deepseek"]!.GetValue<string>()));

            var s2 = new EncryptedCredentialStore(path, p);
            var c = await s2.ReadAsync("deepseek", null);
            var a = Assert.IsType<ApiKeyCredential>(c);
            Assert.Equal("sk-secret-123", a.Key);

            var infos = await s2.ListAsync(null);
            Assert.Equal(new CredentialInfo("deepseek", AuthType.ApiKey), Assert.Single(infos));

            await s2.DeleteAsync("deepseek", null);
            Assert.Null(await s2.ReadAsync("deepseek", null));
            Assert.Empty(await s2.ListAsync(null));
        }

        // ───── SessionHost 级：默认 ModelRuntime 经 EncryptedCredentialStore 落 auth.json，新容器复用 ─────
        using (var ws = new TempWorkspace())
        {
            var host = new ProtectedWorkspaceHost(ws.Root, new TestSecretProtector());
            var sessionHost = new SessionHost(host, new PiSettings(), "w1");
            var options = new AgentSessionOptions("c", "sys", Array.Empty<ITool>());
            try
            {
                var s = await sessionHost.GetOrCreateSessionAsync("c", options, Ct);
                await s.Credentials.SetApiKeyAsync("deepseek", "sk-secret-123", Ct);

                var authPath = Path.Combine(ws.Root, "auth.json");
                Assert.True(File.Exists(authPath));
                Assert.DoesNotContain("sk-secret-123", File.ReadAllText(authPath));

                // 新 SessionHost（同一宿主）：新 ModelRuntime + 新 EncryptedCredentialStore 从 auth.json 读回凭据。
                var sessionHost2 = new SessionHost(host, new PiSettings(), "w1");
                try
                {
                    var s2 = await sessionHost2.GetOrCreateSessionAsync("c", options, Ct);
                    var st = await s2.Credentials.GetStatusAsync("deepseek", Ct);
                    Assert.True(st.Configured);
                    Assert.Equal(AuthKind.ApiKey, st.Kind);
                }
                finally
                {
                    await sessionHost2.DisposeAsync();
                }
            }
            finally
            {
                await sessionHost.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task no_protector_never_writes_auth_json_and_failed_unprotect_reads_as_missing()
    {
        // ───── 实现 IWorkspaceRootSource 但不实现 ISecretProtector：凭据只留内存、不落 auth.json ─────
        using (var ws = new TempWorkspace())
        {
            var host = new WorkspaceHost(ws.Root);
            var sessionHost = new SessionHost(host, new PiSettings(), "w1");
            try
            {
                var session = await sessionHost.GetOrCreateSessionAsync(
                    "c", new AgentSessionOptions("c", "sys", Array.Empty<ITool>()), Ct);
                await session.Credentials.SetApiKeyAsync("deepseek", "sk-x", Ct);

                Assert.False(File.Exists(Path.Combine(ws.Root, "auth.json")));
                var status = await session.Credentials.GetStatusAsync("deepseek", Ct);
                Assert.True(status.Configured);
                Assert.Equal(AuthKind.ApiKey, status.Kind);
            }
            finally
            {
                await sessionHost.DisposeAsync();
            }
        }

        // ───── Protect 返回 null：内存生效、不抛、不写盘；已有 auth.json 保持不动 ─────
        using (var dir = new TempWorkspace())
        {
            var path = Path.Combine(dir.Root, "auth.json");
            var s = new EncryptedCredentialStore(path, new NullProtector());
            await s.ModifyAsync("deepseek", _ => Task.FromResult<Credential?>(new ApiKeyCredential("sk-p")), null);
            Assert.False(File.Exists(path));
            var c = await s.ReadAsync("deepseek", null);
            Assert.Equal("sk-p", Assert.IsType<ApiKeyCredential>(c).Key);

            var old = "{\"version\":1,\"credentials\":{}}";
            File.WriteAllText(path, old);
            var s2 = new EncryptedCredentialStore(path, new NullProtector());
            await s2.ModifyAsync("deepseek", _ => Task.FromResult<Credential?>(new ApiKeyCredential("sk-p2")), null);
            Assert.Equal(old, File.ReadAllText(path));
            var c2 = await s2.ReadAsync("deepseek", null);
            Assert.Equal("sk-p2", Assert.IsType<ApiKeyCredential>(c2).Key);
        }

        // ───── Unprotect 返回 null（密文无 enc: 前缀）：载入时跳过该条，读作缺失 ─────
        using (var dir = new TempWorkspace())
        {
            var path = Path.Combine(dir.Root, "auth.json");
            var garbage = Convert.ToBase64String(Encoding.UTF8.GetBytes("garbage"));
            File.WriteAllText(path, "{\"version\":1,\"credentials\":{\"deepseek\":\"" + garbage + "\"}}");
            var s = new EncryptedCredentialStore(path, new TestSecretProtector());
            Assert.Null(await s.ReadAsync("deepseek", null));
            Assert.Empty(await s.ListAsync(null));
        }
    }

    [Fact]
    public async Task duplicate_keys_in_auth_json_do_not_escape_constructor_and_read_as_empty()
    {
        using var dir = new TempWorkspace();
        var path = Path.Combine(dir.Root, "auth.json");
        // 手改出重复键：JsonNode.Parse 会抛 ArgumentException（不是 JsonException）。
        File.WriteAllText(path, "{\"version\":1,\"credentials\":{\"deepseek\":\"AAAA\",\"deepseek\":\"BBBB\"}}");

        var store = new EncryptedCredentialStore(path, new TestSecretProtector());

        Assert.Empty(await store.ListAsync(null));
        Assert.Null(await store.ReadAsync("deepseek", null));
    }

    /// <summary>没有加密能力的保护器：两个方法恒 <c>null</c>（复现「Protect 失败 → 只内存」）。</summary>
    private sealed class NullProtector : ISecretProtector
    {
        public string? Protect(string plaintext) => null;

        public string? Unprotect(string protectedText) => null;
    }
}
