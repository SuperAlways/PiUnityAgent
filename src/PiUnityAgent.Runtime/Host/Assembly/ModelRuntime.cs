using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Api;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Providers.Auth;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>模型面的生产实现：<see cref="IModelPort"/> + 五个端口 <see cref="IModelCatalog"/> / <see cref="ICredentialStore"/> / <see cref="IModelCatalogAdmin"/> / <see cref="ILlmGateway"/> / <see cref="IVirtualModelPort"/>（spec §4.3–§4.5 / §4.7）。</summary>
/// <remarks>
/// <para><b>一个类、五个端口</b>：模型解析、目录查询、凭据管理、自定义目录、原始请求与虚拟模型注册表读的是同一份
/// <c>Ai.Providers.Models</c> 门面；拆成多个对象就要多处各自持有同一份状态。</para>
/// <para><b>凭据只经 <see cref="CredentialStore"/></b>：<see cref="SetApiKeyAsync"/> 走 <c>ModifyAsync</c>、
/// <see cref="ClearApiKeyAsync"/> 走 <c>DeleteAsync</c>，明文永远不穿过 Runtime 的读面（D-085）。</para>
/// <para><b>锁纪律</b>：<see cref="_gate"/> 只护内存字典（自定义 provider / 模型表与探测记录），
/// 不跨 <c>await</c>、不包 <c>Ai</c> 门面调用之外的 IO。</para>
/// </remarks>
internal sealed class ModelRuntime : IModelPort, IVirtualModelPort, IModelCatalog, ICredentialStore, IModelCatalogAdmin, ILlmGateway
{
    private readonly IPiUnityHost _host;
    private readonly CredentialStore _credentials;
    private readonly Ai.Providers.Models _models;

    /// <summary>护住下面五个内存表的门（Task 3 的写入口、虚拟模型注册表与本 task 的读口共用）。</summary>
    private readonly object _gate = new object();

    /// <summary>自定义 provider 注册表（Task 3 填；本 task 只读）。</summary>
    private readonly Dictionary<string, CustomProvider> _customProviders = new Dictionary<string, CustomProvider>(StringComparer.Ordinal);

    /// <summary>自定义 provider 的 id 集合（Task 3 填；本 task 的 <see cref="Providers"/> 用它定 <c>IsCustom</c>）。</summary>
    private readonly HashSet<string> _customProviderIds = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>自定义模型元数据表（Task 3 填；本 task 的 <see cref="Resolve(ModelRef)"/> 先查它）。</summary>
    private readonly Dictionary<(string Provider, string ModelId), ModelInfo> _customModels =
        new Dictionary<(string Provider, string ModelId), ModelInfo>();

    /// <summary>虚拟模型注册表（按注册序；同 <c>(Provider, Id)</c> 原位替换）。由 <see cref="_gate"/> 保护。</summary>
    private readonly List<VirtualModelDefinition> _virtualModels = new List<VirtualModelDefinition>();

    /// <summary>每个 provider 最近一次 <see cref="TestAsync"/> 的结果；Set/Clear 成功后清掉。</summary>
    private readonly Dictionary<string, ProbeResult> _lastProbes = new Dictionary<string, ProbeResult>(StringComparer.Ordinal);

    internal ModelRuntime(IPiUnityHost host, CredentialStore? credentials = null,
                          bool registerBuiltIns = true, IAuthContext? authContext = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _credentials = credentials ?? new InMemoryCredentialStore();
        _models = new Ai.Providers.Models(new CreateModelsOptions
        {
            Credentials = _credentials,
            AuthContext = authContext,
        });

        Stream = (model, transcript, options) =>
        {
            var simple = options as SimpleStreamOptions ?? new SimpleStreamOptions
            {
                CancellationToken = options?.CancellationToken ?? default,
                SessionId = options?.SessionId,
                ApiKey = options?.ApiKey,
                MaxTokens = options?.MaxTokens,
                Temperature = options?.Temperature,
            };
            simple = simple with { Fetch = _host.Transport.SendAsync };
            return _models.StreamSimple(model, new Context { Messages = transcript.Messages }, simple);
        };

        if (!registerBuiltIns) return;

        _models.SetProvider(OpenAiProvider.Create());
        _models.SetProvider(AnthropicProvider.Create());
        _models.SetProvider(DeepseekProvider.Create());
        _models.SetProvider(GoogleProvider.Create());
        _models.SetProvider(GroqProvider.Create());
        _models.SetProvider(FireworksProvider.Create());
        _models.SetProvider(MinimaxProvider.Create());
        _models.SetProvider(MoonshotProvider.Create());
        _models.SetProvider(OpenRouterProvider.Create());
        _models.SetProvider(QwenTokenPlanProvider.Create());
        _models.SetProvider(VercelAiGatewayProvider.Create());
        _models.SetProvider(XaiProvider.Create());
        _models.SetProvider(XiaomiProvider.Create());
        _models.SetProvider(ZaiProvider.Create());
    }

    /// <summary>内部 <c>Ai</c> 门面；测试用来 <c>SetProvider</c>（换 faux / 记录用 provider）。</summary>
    internal Ai.Providers.Models Models => _models;

    /// <inheritdoc />
    /// <remarks>
    /// <para>顺序：<see cref="_customModels"/> → 虚拟模型注册表（按 <c>(Provider, ModelId)</c>）→ <c>Ai</c> 的目录；
    /// 都不中返回 <c>null</c>。虚拟模型只做目录 + 解析；<see cref="IModelPort.Resolve(ModelRef?)"/> 不认虚拟（<c>Route</c> 归 P5.9）。</para>
    /// </remarks>
    public ModelInfo? Resolve(ModelRef model)
    {
        VirtualModelDefinition? virtualModel = null;
        lock (_gate)
        {
            if (_customModels.TryGetValue((model.Provider, model.ModelId), out var custom)) return custom;

            foreach (var def in _virtualModels)
            {
                if (!string.Equals(def.Provider, model.Provider, StringComparison.Ordinal)
                    || !string.Equals(def.Id, model.ModelId, StringComparison.Ordinal)) continue;
                virtualModel = def;
                break;
            }
        }

        if (virtualModel is not null) return ToVirtualModelInfo(virtualModel);

        var found = _models.GetModel(model.Provider, model.ModelId);
        return found is null ? null : ModelMapping.ToModelInfo(found);
    }

    /// <inheritdoc />
    /// <remarks>只认物理模型：虚拟 ref 恒返回 <c>null</c>（虚拟模型只做目录 + 解析，<c>Route</c> 归 P5.9）。</remarks>
    public Model? Resolve(ModelRef? preferred)
    {
        if (preferred is null) return null;

        var target = preferred.Value;
        var model = _models.GetModel(target.Provider, target.ModelId);
        if (model is null) return null;
        return _models.CheckAuthAsync(target.Provider).GetAwaiter().GetResult() is null ? null : model;
    }

    /// <inheritdoc />
    /// <remarks>每次把宿主传输（<c>Transport.SendAsync</c>）塞进交给 <c>Models.StreamSimple</c> 的那份
    /// <see cref="SimpleStreamOptions"/>；选项若是 <see cref="StreamOptions"/> 基础形状，先新建
    /// <see cref="SimpleStreamOptions"/> 并拷 <c>CancellationToken</c> / <c>SessionId</c> / <c>ApiKey</c> /
    /// <c>MaxTokens</c> / <c>Temperature</c>，再 <c>with { Fetch = _host.Transport.SendAsync }</c>。</remarks>
    public StreamFn Stream { get; }

    /// <inheritdoc />
    public IReadOnlyList<ProviderInfo> Providers
    {
        get
        {
            lock (_gate)
            {
                var list = new List<ProviderInfo>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var provider in _models.GetProviders())
                {
                    seen.Add(provider.Id);
                    list.Add(new ProviderInfo(
                        provider.Id,
                        provider.Name,
                        provider.BaseUrl,
                        _customProviderIds.Contains(provider.Id))
                    {
                        SupportsModelListing = provider is IRefreshableProvider,
                    });
                }

                foreach (var custom in _customProviders.Values)
                {
                    if (!seen.Add(custom.Name)) continue;
                    list.Add(new ProviderInfo(custom.Name, custom.DisplayName, custom.BaseUrl, IsCustom: true));
                }

                return list;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks><b>不过滤凭据</b>：目录查询列的是"有哪些模型"，不是"现在能用哪些"。
    /// 物理列表之后并入挂在 <paramref name="providerId"/> 下的虚拟条目（注册序）。</remarks>
    public Task<IReadOnlyList<ModelInfo>> GetModelsAsync(string providerId, CancellationToken ct)
    {
        if (providerId is null) throw new ArgumentNullException(nameof(providerId));
        ct.ThrowIfCancellationRequested();

        VirtualModelDefinition[] virtuals;
        lock (_gate) virtuals = _virtualModels.ToArray();

        var models = _models.GetModels(providerId).Select(ModelMapping.ToModelInfo).ToList();
        foreach (var def in virtuals)
        {
            if (string.Equals(def.Provider, providerId, StringComparison.Ordinal))
                models.Add(ToVirtualModelInfo(def));
        }

        return Task.FromResult<IReadOnlyList<ModelInfo>>(models);
    }

    /// <inheritdoc />
    /// <remarks><b>过滤凭据</b>：委托给 <c>Models.GetAvailableAsync</c>（无凭据的 provider 整家跳过）。
    /// 之后并入<b>全部</b>虚拟条目（注册序；虚拟模型不另做凭据过滤）。</remarks>
    public async Task<IReadOnlyList<ModelInfo>> GetAvailableAsync(CancellationToken ct)
    {
        var available = await _models.GetAvailableAsync(null, new AuthOperationOptions { CancellationToken = ct })
            .ConfigureAwait(false);

        VirtualModelDefinition[] virtuals;
        lock (_gate) virtuals = _virtualModels.ToArray();

        var list = available.Select(ModelMapping.ToModelInfo).ToList();
        foreach (var def in virtuals) list.Add(ToVirtualModelInfo(def));
        return list;
    }

    /// <inheritdoc />
    /// <remarks>锁内按 <c>(Provider, ModelId)</c> Ordinal 精确查 <see cref="_virtualModels"/>；无 → <c>null</c>（不抛）。</remarks>
    public VirtualModelDefinition? FindVirtualModel(ModelRef model)
    {
        lock (_gate)
        {
            foreach (var def in _virtualModels)
            {
                if (string.Equals(def.Provider, model.Provider, StringComparison.Ordinal)
                    && string.Equals(def.Id, model.ModelId, StringComparison.Ordinal)) return def;
            }

            return null;
        }
    }

    /// <summary>注册（或原位替换）一个虚拟模型定义。</summary>
    /// <remarks>
    /// <para>虚拟模型只做目录 + 解析；<see cref="IModelPort.Resolve(ModelRef?)"/> 不认虚拟（<c>Route</c> 归 P5.9）。</para>
    /// <para><paramref name="definition"/> 为 <c>null</c> → <see cref="ArgumentNullException"/>；<c>Provider</c> / <c>Id</c>
    /// 为空或 <c>Route</c> 为 <c>null</c> → <see cref="ArgumentException"/>；与物理模型撞名 → 返回 <c>false</c>（不注册）；
    /// 同 <c>(Provider, Id)</c> 已在表里 → 原位替换（保持注册序）；否则追加；成功返回 <c>true</c>。</para>
    /// </remarks>
    internal bool AddVirtualModel(VirtualModelDefinition definition)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        if (string.IsNullOrEmpty(definition.Provider))
            throw new ArgumentException("虚拟模型的 Provider 不能为空。", nameof(definition));
        if (string.IsNullOrEmpty(definition.Id))
            throw new ArgumentException("虚拟模型的 Id 不能为空。", nameof(definition));
        if (definition.Route is null)
            throw new ArgumentException("虚拟模型的 Route 不能为 null。", nameof(definition));

        lock (_gate)
        {
            if (_models.GetModel(definition.Provider, definition.Id) is not null) return false;

            for (var i = 0; i < _virtualModels.Count; i++)
            {
                var existing = _virtualModels[i];
                if (!string.Equals(existing.Provider, definition.Provider, StringComparison.Ordinal)
                    || !string.Equals(existing.Id, definition.Id, StringComparison.Ordinal)) continue;
                _virtualModels[i] = definition;
                return true;
            }

            _virtualModels.Add(definition);
            return true;
        }
    }

    /// <summary>按引用移除已注册的虚拟模型定义；不在表里返回 <c>false</c>。</summary>
    /// <remarks><paramref name="definition"/> 为 <c>null</c> → <see cref="ArgumentNullException"/>；按
    /// <see cref="object.ReferenceEquals"/> 匹配（内容相同的另一份定义不算），找到并移除返回 <c>true</c>。</remarks>
    internal bool RemoveVirtualModel(VirtualModelDefinition definition)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));

        lock (_gate)
        {
            for (var i = 0; i < _virtualModels.Count; i++)
            {
                if (!ReferenceEquals(_virtualModels[i], definition)) continue;
                _virtualModels.RemoveAt(i);
                return true;
            }

            return false;
        }
    }

    /// <inheritdoc />
    public async Task<CredentialStatus> GetStatusAsync(string providerId, CancellationToken ct)
    {
        var check = await _models.CheckAuthAsync(providerId, new AuthOperationOptions { CancellationToken = ct })
            .ConfigureAwait(false);

        ProbeResult? lastProbe;
        lock (_gate) _lastProbes.TryGetValue(providerId, out lastProbe);

        var kind = check is null
            ? AuthKind.None
            : check.Type == AuthType.OAuth ? AuthKind.OAuth : AuthKind.ApiKey;
        return new CredentialStatus(check is not null, kind, lastProbe);
    }

    /// <inheritdoc />
    public async Task SetApiKeyAsync(string providerId, string apiKey, CancellationToken ct)
    {
        await _credentials.ModifyAsync(
            providerId,
            _ => Task.FromResult<Credential?>(new ApiKeyCredential(apiKey)),
            new AuthOperationOptions { CancellationToken = ct }).ConfigureAwait(false);

        lock (_gate) _lastProbes.Remove(providerId);
    }

    /// <inheritdoc />
    public async Task ClearApiKeyAsync(string providerId, CancellationToken ct)
    {
        await _credentials.DeleteAsync(providerId, new AuthOperationOptions { CancellationToken = ct })
            .ConfigureAwait(false);

        lock (_gate) _lastProbes.Remove(providerId);
    }

    /// <inheritdoc />
    /// <remarks><b>会花钱</b>：真发一次 <c>MaxTokens = 1</c> 的请求；<paramref name="modelId"/> 为 <c>null</c> 取该厂商第一个模型。
    /// 失败一律编码进 <see cref="ProbeResult"/>（<c>Ok = false</c>），不抛。</remarks>
    public async Task<ProbeResult> TestAsync(string providerId, string? modelId, CancellationToken ct)
    {
        var model = modelId is null
            ? _models.GetModels(providerId).FirstOrDefault()
            : _models.GetModel(providerId, modelId);

        ProbeResult result;
        if (model is null)
        {
            result = new ProbeResult(false, null, "unknown provider/model");
        }
        else
        {
            try
            {
                var assistant = await _models.CompleteSimpleAsync(
                    model,
                    new Context
                    {
                        Messages = new[]
                        {
                            new UserMessage
                            {
                                Content = MessageContent.From("ping"),
                                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            },
                        },
                    },
                    new SimpleStreamOptions
                    {
                        MaxTokens = 1,
                        CancellationToken = ct,
                        Fetch = _host.Transport.SendAsync,
                        // 探测也是一次独立会话：带上一次性 SessionId，OpenCode 系接口才会附带 x-opencode-session
                        // （否则 TestAsync 在 opencode.ai 主机上会被 400 MissingSessionID 拒绝；真实聊天由 AgentLoop 传入会话 id）。
                        SessionId = "probe-" + Guid.NewGuid().ToString("N"),
                    }).ConfigureAwait(false);

                var ok = assistant.StopReason != StopReason.Error;
                result = new ProbeResult(ok, null, ok ? null : assistant.ErrorMessage);
            }
            catch (Exception ex)
            {
                result = new ProbeResult(false, null, ex.Message);
            }
        }

        lock (_gate) _lastProbes[providerId] = result;
        return result;
    }

    /// <inheritdoc />
    /// <remarks>校验（Name / BaseUrl 非空；<c>Api</c> 为 <see cref="CustomProviderApis"/> 之一；Google 协议仅
    /// <see cref="AuthScheme.Bearer"/>）后记进 <see cref="_customProviders"/> / <see cref="_customProviderIds"/>，
    /// 再按该家已有的自定义模型（初次为空）重建 provider；同名重复注册即覆盖配置。</remarks>
    public void UpsertCustomProvider(CustomProvider provider)
    {
        if (provider is null) throw new ArgumentNullException(nameof(provider));
        if (string.IsNullOrWhiteSpace(provider.Name))
            throw new ArgumentException("自定义 provider 的 Name 不能为空。", nameof(provider));
        if (string.IsNullOrWhiteSpace(provider.BaseUrl))
            throw new ArgumentException("自定义 provider 的 BaseUrl 不能为空。", nameof(provider));
        if (!CustomProviderApis.IsSupported(provider.Api))
            throw new ArgumentException(
                $"自定义 provider 的 Api 不支持：\"{provider.Api}\"（可选：{CustomProviderApis.OpenAiCompletions} / "
                + $"{CustomProviderApis.AnthropicMessages} / {CustomProviderApis.GoogleGenerativeAi}）。",
                nameof(provider));
        if (string.Equals(provider.Api, CustomProviderApis.GoogleGenerativeAi, StringComparison.Ordinal)
            && provider.Scheme != AuthScheme.Bearer)
            throw new ArgumentException("Google 协议的自定义 provider 仅支持 AuthScheme.Bearer。", nameof(provider));

        lock (_gate)
        {
            _customProviders[provider.Name] = provider;
            _customProviderIds.Add(provider.Name);
            RebuildProvider(provider.Name);
        }
    }

    /// <inheritdoc />
    /// <remarks>元数据原样存进 <see cref="_customModels"/>（<see cref="Resolve(ModelRef)"/> 先查它）；
    /// 该家已是自定义 provider 时立刻重建，否则等 <see cref="UpsertCustomProvider"/> 落地时一并带出。</remarks>
    public void UpsertCustomModel(string providerId, ModelInfo model)
    {
        if (providerId is null) throw new ArgumentNullException(nameof(providerId));
        if (model is null) throw new ArgumentNullException(nameof(model));
        if (!string.Equals(model.Ref.Provider, providerId, StringComparison.Ordinal))
            throw new ArgumentException("模型的 Provider 必须与 providerId 一致。", nameof(model));

        lock (_gate)
        {
            _customModels[(providerId, model.Ref.ModelId)] = model;
            if (_customProviders.ContainsKey(providerId)) RebuildProvider(providerId);
        }
    }

    /// <inheritdoc />
    /// <remarks><paramref name="modelId"/> 为 <c>null</c> 时删整家（自定义表 + <c>Models.DeleteProvider</c>，
    /// 内置 provider 不受影响）；否则只删该模型并重建该家。返回值 = 删之前是否存在。</remarks>
    public bool RemoveCustom(string providerId, string? modelId)
    {
        if (providerId is null) throw new ArgumentNullException(nameof(providerId));

        lock (_gate)
        {
            if (modelId is null)
            {
                var existed = _customProviderIds.Remove(providerId);
                if (_customProviders.Remove(providerId)) existed = true;

                var staleKeys = _customModels.Keys
                    .Where(key => string.Equals(key.Provider, providerId, StringComparison.Ordinal))
                    .ToList();
                foreach (var key in staleKeys) _customModels.Remove(key);

                // 只在之前存在自定义 provider 时删门面条目：避免 RemoveCustom("openai", null) 误删内置 provider。
                if (existed) _models.DeleteProvider(providerId);
                return existed;
            }

            var removed = _customModels.Remove((providerId, modelId));
            if (removed) RebuildProvider(providerId);
            return removed;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>未知 provider 或不支持模型列表（非 <c>IRefreshableProvider</c>）先于联网返回单条 <c>Unsupported</c> outcome。
    /// 联网经 <c>Models.RefreshAsync</c>（注入宿主传输 <see cref="_host"/>.<c>Transport.SendAsync</c>），失败一律映射进
    /// <see cref="ModelRefreshOutcome"/>（<c>Errors</c> → <c>Failed</c>，<c>Skipped</c> → <c>NoCredential</c>，
    /// <c>Refreshed</c> → <c>Ok</c> + 本次拉取的 chat 清单）。</para>
    /// <para><b>取消抛 <see cref="OperationCanceledException"/></b>：既覆盖调用方取消，也覆盖 <c>Aborted=true</c>
    /// 但 <paramref name="ct"/> 未取消（内部 OCE）的情形。</para>
    /// </remarks>
    public async Task<ModelRefreshResult> RefreshModelsAsync(string? providerId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (providerId is not null)
        {
            var provider = _models.GetProvider(providerId);
            if (provider is null)
            {
                return new ModelRefreshResult(new[]
                {
                    new ModelRefreshOutcome(providerId, ModelRefreshStatus.Unsupported, Array.Empty<ModelInfo>(),
                        $"Unknown provider: {providerId}"),
                });
            }
            if (provider is not IRefreshableProvider)
            {
                return new ModelRefreshResult(new[]
                {
                    new ModelRefreshOutcome(providerId, ModelRefreshStatus.Unsupported, Array.Empty<ModelInfo>(),
                        $"Provider \"{providerId}\" does not support model listing."),
                });
            }
        }

        var result = await _models.RefreshAsync(new ModelsRefreshOptions
        {
            Providers = providerId is null ? null : new[] { providerId },
            Fetch = _host.Transport.SendAsync,
            CancellationToken = ct,
        }).ConfigureAwait(false);

        if (result.Aborted || ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw new OperationCanceledException("Model refresh aborted.", ct);
        }

        // IRefreshableProvider 不继承 IProvider（无 Id）：按 provider 顺序过滤再取 Id（保持遍历序）。
        var targets = providerId is not null
            ? new[] { providerId }
            : _models.GetProviders().Where(provider => provider is IRefreshableProvider).Select(provider => provider.Id).ToArray();

        var outcomes = new List<ModelRefreshOutcome>(targets.Length);
        foreach (var id in targets)
        {
            if (result.Errors.TryGetValue(id, out var error))
            {
                outcomes.Add(new ModelRefreshOutcome(id, ModelRefreshStatus.Failed,
                    Array.Empty<ModelInfo>(), error.Message));
            }
            else if (result.Skipped.Contains(id, StringComparer.Ordinal))
            {
                outcomes.Add(new ModelRefreshOutcome(id, ModelRefreshStatus.NoCredential,
                    Array.Empty<ModelInfo>(), $"No credential configured for provider \"{id}\"."));
            }
            else if (result.Refreshed.TryGetValue(id, out var fetched))
            {
                var models = fetched.OfType<Model>().Select(ModelMapping.ToModelInfo).ToList();
                outcomes.Add(new ModelRefreshOutcome(id, ModelRefreshStatus.Ok, models, null));
            }
            else
            {
                outcomes.Add(new ModelRefreshOutcome(id, ModelRefreshStatus.Ok,
                    Array.Empty<ModelInfo>(), null));
            }
        }
        return new ModelRefreshResult(outcomes);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para><b>顺序</b>：解析模型 → 校验 <c>api</c> 是三种受支持值之一（否则 <see cref="NotSupportedException"/>，
    /// 先于取凭据）→ <c>GetAuthAsync</c>（<c>null</c> → <see cref="InvalidOperationException"/>）→
    /// 用 <c>auth.Auth.BaseUrl ?? modelObj.BaseUrl</c> 拼 URL → 经宿主传输发出。</para>
    /// <para><b>请求头</b>：恒发 <c>content-type: application/json</c>（传输层不补头）；<c>Auth.Headers</c> 最后并入，
    /// 可覆盖它或其它默认头。</para>
    /// <para><b>不碰网络</b>：请求只走 <see cref="_host"/> 的 <c>Transport.SendAsync</c>，与流式路径同一条路。</para>
    /// </remarks>
    public async Task<JsonNode> SendRawAsync(ModelRef model, JsonNode payload, LlmGatewayOptions? options, CancellationToken ct)
    {
        var modelObj = _models.GetModel(model.Provider, model.ModelId)
            ?? throw new ArgumentException($"未知模型：{model.Provider}/{model.ModelId}", nameof(model));

        var api = modelObj.Api;
        if (api != "openai-completions" && api != "openai-responses" && api != "anthropic-messages")
            throw new NotSupportedException($"SendRawAsync 不支持 api \"{api}\"。");

        var auth = await _models.GetAuthAsync(modelObj, new AuthResolutionOverrides { Signal = ct })
            .ConfigureAwait(false);
        if (auth is null)
            throw new InvalidOperationException($"provider \"{model.Provider}\" 没有可用凭据。");

        var baseUrl = auth.Auth.BaseUrl ?? modelObj.BaseUrl;
        var suffix = api == "openai-completions" ? "/chat/completions"
            : api == "openai-responses" ? "/responses"
            : "/v1/messages";
        var url = baseUrl.TrimEnd('/') + suffix;

        var headers = new FetchHeaders
        {
            ["content-type"] = "application/json",
        };
        if (!string.IsNullOrEmpty(auth.Auth.ApiKey))
            headers["authorization"] = "Bearer " + auth.Auth.ApiKey;
        if (api == "anthropic-messages")
            headers["anthropic-version"] = "2023-06-01";
        // Auth.Headers（provider 自己的头）最后并入：可覆盖上面任何默认头，null 值表示抑制。
        if (auth.Auth.Headers is not null)
        {
            foreach (var entry in auth.Auth.Headers)
                headers[entry.Key] = entry.Value;
        }

        var request = new FetchRequest("POST", url, headers, Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var fetchOptions = new FetchOptions
        {
            ConnectTimeout = options?.Timeout,
            MaxResponseBytes = options?.MaxResponseBytes,
        };

        var response = await _host.Transport.SendAsync(request, fetchOptions, ct).ConfigureAwait(false);
        await using (response)
        {
            string body;
            using (var reader = new StreamReader(response.Body, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync().ConfigureAwait(false);
            }

            var status = response.StatusCode;
            if (status >= 200 && status < 300) return JsonNode.Parse(body)!;

            throw new FetchException(FetchErrorKind.Protocol, $"{status}: {body}")
            {
                StatusCode = status,
                ErrorBody = body,
            };
        }
    }

    /// <summary>虚拟模型定义 → 目录元数据（逐字段；<c>Route</c> 不进 <see cref="ModelInfo"/>）。</summary>
    private static ModelInfo ToVirtualModelInfo(VirtualModelDefinition definition)
        => new ModelInfo(
            new ModelRef(definition.Provider, definition.Id),
            string.IsNullOrEmpty(definition.Name) ? definition.Id : definition.Name,
            definition.ContextWindow ?? 0,
            definition.MaxOutputTokens ?? 0,
            definition.ThinkingLevels is { Count: > 0 },
            definition.ThinkingLevels ?? Array.Empty<ThinkingLevel>(),
            SupportsTools: true,
            IsVirtual: true,
            Pricing: null);

    /// <summary>按该家当前的 <see cref="_customModels"/> 重建 <c>Ai</c> provider 并塞回门面。</summary>
    /// <remarks>调用方须持 <see cref="_gate"/>；非自定义 provider 直接返回。模型按 ModelId 排序以保证
    /// 顺序稳定（不依赖字典插入序）。</remarks>
    private void RebuildProvider(string providerId)
    {
        if (!_customProviders.TryGetValue(providerId, out var custom)) return;

        var api = custom.Api;
        var models = _customModels
            .Where(pair => string.Equals(pair.Key.Provider, providerId, StringComparison.Ordinal))
            .OrderBy(pair => pair.Key.ModelId, StringComparer.Ordinal)
            .Select(pair => (ProviderModel)ModelMapping.ToAiModel(pair.Value, providerId, custom.BaseUrl, api))
            .ToArray();

        var provider = ProviderFactory.Create(new CreateProviderOptions
        {
            Id = custom.Name,
            Name = string.IsNullOrWhiteSpace(custom.DisplayName) ? custom.Name : custom.DisplayName,
            BaseUrl = custom.BaseUrl,
            Auth = BuildAuth(custom),
            Models = models,
            Api = api switch
            {
                CustomProviderApis.AnthropicMessages => AnthropicMessages.Streams(),
                CustomProviderApis.GoogleGenerativeAi => GoogleGenerativeAi.Streams(),
                _ => OpenAiCompletions.Streams(),
            },
        });

        _models.SetProvider(provider);
    }

    /// <summary><see cref="AuthScheme"/> → <c>Ai</c> 的 <see cref="ProviderAuth"/> 映射（spec §4.5 表）。</summary>
    /// <remarks>key 取自 stored <see cref="ApiKeyCredential.Key"/>；<see cref="AuthScheme.None"/> 恒返回空
    /// <see cref="ModelAuth"/> 的 <see cref="AuthResult"/>，不读凭据。</remarks>
    private static ProviderAuth BuildAuth(CustomProvider p)
    {
        Func<ApiKeyResolveInput, CancellationToken, Task<AuthResult?>> resolve;
        switch (p.Scheme)
        {
            case AuthScheme.ApiKeyHeader:
            {
                var headerName = string.IsNullOrWhiteSpace(p.ApiKeyHeaderName) ? "x-api-key" : p.ApiKeyHeaderName!;
                resolve = (input, _) =>
                {
                    var key = input.Credential?.Key;
                    if (string.IsNullOrEmpty(key)) return Task.FromResult<AuthResult?>(null);
                    return Task.FromResult<AuthResult?>(new AuthResult(
                        new ModelAuth
                        {
                            Headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                            {
                                [headerName] = key,
                                ["authorization"] = null,
                            },
                        },
                        null,
                        "stored credential"));
                };
                break;
            }

            case AuthScheme.None:
                resolve = (_, _) => Task.FromResult<AuthResult?>(new AuthResult(new ModelAuth(), null, "none"));
                break;

            case AuthScheme.Bearer:
                resolve = (input, _) =>
                {
                    var key = input.Credential?.Key;
                    if (string.IsNullOrEmpty(key)) return Task.FromResult<AuthResult?>(null);
                    return Task.FromResult<AuthResult?>(new AuthResult(
                        new ModelAuth { ApiKey = key }, null, "stored credential"));
                };
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(p), p.Scheme, "未知的认证方式。");
        }

        return new ProviderAuth
        {
            ApiKey = new ApiKeyAuth { Name = p.Name, Resolve = resolve },
        };
    }
}
