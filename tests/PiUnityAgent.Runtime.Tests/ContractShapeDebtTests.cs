using System.Reflection;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P5.0 的断言欠账：Tasks 2–8 的 review 各自点名了"只钉个数、不钉形状"的盲区。</summary>
/// <remarks>
/// <para><b>期望值的来源</b>：Tasks 2–8 已按 <c>24-b</c> 审过一遍的形状。本文件是<b>回归锁</b>，
/// 不是形状的重新推导——任何一条红了，先回 <c>24-b</c> 查，不要改测试（<c>32</c> §三）。</para>
/// <para><b>为什么与 <see cref="ContractShapeTests"/> 分开</b>：那边是建的时候顺手写的数量断言，
/// 这边是 review 发现的盲区。来源不同，混在一起下一次 review 会分不清哪条是契约、哪条是补丁。</para>
/// </remarks>
public sealed class ContractShapeDebtTests
{
    private static int MemberCount(Type t) => ContractShapeTests.MemberCount(t);

    // 成员名（不含继承的 object 成员）：顺序无关，取排序后比较。
    private static string[] DeclaredMemberNames(Type t) =>
        t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
         .Where(m => m is MethodInfo { IsSpecialName: false } or PropertyInfo)
         .Select(m => m.Name)
         .OrderBy(n => n, StringComparer.Ordinal)
         .ToArray();

    // ═══ A · AgentStatus 的 33 个字段（欠账 1，Task 2；P5.3 补第 32 个；P5.8 补第 33 个 CacheWarming）═══

    // 只数个数抓不到"改回 bool"或"重命名一个字段"——两者都还是 33。这里逐个钉名字。
    // 排序用 Ordinal（不随 culture 变），下面这个数组已按 Ordinal 排好。
    private static readonly string[] AgentStatusFields =
    {
        "ActiveToolNames", "AutoCompactionEnabled", "AutoRetryEnabled", "CacheWarming", "ConsecutiveFailures",
        "ContextPercent", "ContextTokens", "ContextWindow", "CurrentTool",
        "DroppedEventCount", "HasPendingCommandOutput", "IsCommandRunning", "IsCompacting", "IsRetrying",
        "LastError", "LastHeartbeatTicks", "LastUsedModel", "ModelName",
        "ModelScope", "NextRetryAtTicks", "PendingInjectedCount", "PendingMessageCount",
        "PendingWriteCount", "Phase", "ProviderName", "QueuePolicy",
        "ResourceErrorCount", "RetryAttempt", "SessionKey", "ThinkingLevel",
        "TurnIndex", "UnresolvedQuarantineCount", "WorldGeneration",
    };

    [Fact]
    public void A1_AgentStatus_has_exactly_these_33_field_names()
    {
        var actual = typeof(AgentStatus).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is not null)
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(AgentStatusFields, actual);
    }

    // 33 个字段的**类型**逐个钉住：A1 管名字，这里管类型。原版只钉了 9 个"高风险"字段，
    // review 实测 ConsecutiveFailures int→long 全绿——逐条写，失败信息直接点名是哪个字段。
    [Fact]
    public void A2_AgentStatus_has_exactly_these_33_field_types()
    {
        static Type T(string name) => typeof(AgentStatus).GetProperty(name)!.PropertyType;

        Assert.Equal(typeof(AgentPhase), T("Phase"));
        Assert.Equal(typeof(bool), T("IsCompacting"));
        Assert.Equal(typeof(bool), T("IsRetrying"));
        Assert.Equal(typeof(int), T("TurnIndex"));
        Assert.Equal(typeof(string), T("CurrentTool"));
        Assert.Equal(typeof(int), T("RetryAttempt"));
        Assert.Equal(typeof(string), T("LastError"));
        Assert.Equal(typeof(bool), T("IsCommandRunning"));
        Assert.Equal(typeof(bool), T("HasPendingCommandOutput"));
        Assert.Equal(typeof(string), T("SessionKey"));            // D-256：业务键是 string，不是类型
        Assert.Equal(typeof(long), T("WorldGeneration"));
        Assert.Equal(typeof(string), T("ModelName"));
        Assert.Equal(typeof(string), T("ProviderName"));
        Assert.Equal(typeof(PiUnityAgent.Ai.Types.ThinkingLevel), T("ThinkingLevel"));   // 枚举在 Ai.Types
        Assert.Equal(typeof(QueuePolicy), T("QueuePolicy"));
        Assert.Equal(typeof(IReadOnlyList<ModelRef>), T("ModelScope"));
        Assert.Equal(typeof(string), T("LastUsedModel"));
        Assert.Equal(typeof(bool), T("AutoCompactionEnabled"));
        Assert.Equal(typeof(bool), T("AutoRetryEnabled"));
        Assert.Equal(typeof(CacheWarmingStatus), T("CacheWarming"));   // 可空性归 A4
        Assert.Equal(typeof(int?), T("ContextTokens"));           // null = 未知
        Assert.Equal(typeof(int), T("ContextWindow"));
        Assert.Equal(typeof(int?), T("ContextPercent"));
        Assert.Equal(typeof(IReadOnlyList<string>), T("ActiveToolNames"));
        Assert.Equal(typeof(int), T("ResourceErrorCount"));        // 24-b §3.4：int，不是 bool（D-267①）
        Assert.Equal(typeof(long), T("LastHeartbeatTicks"));       // ticks 一律 long
        Assert.Equal(typeof(int), T("ConsecutiveFailures"));
        Assert.Equal(typeof(int), T("DroppedEventCount"));          // 21 §7.3：丢事件必须可观测
        Assert.Equal(typeof(long?), T("NextRetryAtTicks"));
        Assert.Equal(typeof(int), T("PendingMessageCount"));
        Assert.Equal(typeof(int), T("PendingInjectedCount"));
        Assert.Equal(typeof(int), T("PendingWriteCount"));
        Assert.Equal(typeof(int), T("UnresolvedQuarantineCount"));
    }

    // string 与 string? 在 PropertyType 上是同一个类型——A2 钉不出可空性。
    // 这三个的 null 有业务含义（没在跑工具 / 没出错 / 没换过模型），改成非空就得编哨兵值。
    [Fact]
    public void A3_AgentStatus_nullable_string_fields_are_nullable()
    {
        foreach (var name in new[] { "CurrentTool", "LastError", "LastUsedModel" })
            Assert.Equal(NullabilityState.Nullable,
                new NullabilityInfoContext().Create(typeof(AgentStatus).GetProperty(name)!).ReadState);
    }

    // A2 的 PropertyType 对 CacheWarmingStatus 与 CacheWarmingStatus? 是同一个类型——可空性要读 nullability 元数据。
    // null = Off / 未启用（19 §四 / 23 §6.2.5 / D-156），P5.8 第 33 个存值。
    [Fact]
    public void A4_AgentStatus_CacheWarming_is_nullable()
        => Assert.Equal(NullabilityState.Nullable,
            new NullabilityInfoContext().Create(typeof(AgentStatus).GetProperty("CacheWarming")!).ReadState);

    // ═══ B · entry 的默认值语义（欠账 2，Task 3）═══

    // PropertyType 对 string 与 string? 都是 string——可空性要读 nullability 元数据才分得出。
    [Fact]
    public void B1_SessionEntry_ParentId_is_nullable()
    {
        var p = typeof(SessionEntry).GetProperty("ParentId")!;
        Assert.Equal(typeof(string), p.PropertyType);
        Assert.Equal(NullabilityState.Nullable, new NullabilityInfoContext().Create(p).ReadState);
    }

    // D-237 / D-274 情形②：空串是无效切点，这一条的四处同理。反射读不到字段初始化器，
    // 只能构造出来看——四个 record 都没有位置参数，new() 直接可用。
    [Fact]
    public void B2_FirstKeptEntryId_has_no_default_anywhere()
    {
        Assert.Null(new CompactionEntry().FirstKeptEntryId);
        Assert.Null(new CompactionOutput().FirstKeptEntryId);
        Assert.Null(new CompactionPlan().FirstKeptEntryId);
        Assert.Null(new CompactProposal().FirstKeptEntryId);
    }

    // D-274 的反面：有合法默认值的必须给默认值。Id 的空串表示"尚未分配"，不是无效值。
    [Fact]
    public void B3_SessionEntry_Id_defaults_to_empty_not_null()
        => Assert.Equal(string.Empty, new CompactionEntry().Id);

    // ═══ C · payload 的字段形状（欠账 3，Task 4）═══

    // 两个 Reason 同名不同义（21 §4.2）。"统一成一个枚举"是很容易犯的错——
    // 统一之后两边都还是枚举，只数个数抓不到。
    [Fact]
    public void C1_two_Reason_fields_are_different_enums()
    {
        Assert.Equal(typeof(CompactionMode),
            typeof(CompactionStartedPayload).GetProperty("Reason")!.PropertyType);
        Assert.Equal(typeof(CompactionTrigger?),
            typeof(RetryStartedPayload).GetProperty("Reason")!.PropertyType);
    }

    [Fact]
    public void C2_MessageEndedPayload_Role_is_MessageRole()
        => Assert.Equal(typeof(MessageRole),
            typeof(MessageEndedPayload).GetProperty("Role")!.PropertyType);

    // EntryAppended 的载荷（21 §9.2.1）：3 个字段，且不以 Payload 结尾——
    // 它是 5 个"复用既有 DTO"的 Kind 里唯一由本层新建的那个。
    [Fact]
    public void C3_EntrySummary_has_3_fields()
    {
        var props = typeof(EntrySummary).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(new[] { "EntryId", "Kind", "TimestampUtcTicks" },
            props.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    // ═══ D · 空 record 与"不该存在的类型"（欠账 4，Task 5）═══

    // TODO #39 到期：P5.6 拍板 ContextPreview 四字段（spec §4.5）——逐个钉名字与类型，不放宽成"至少"。
    // TODO #36 到期：P5.8 拍板 Diagnostics 八字段（spec §4.9.1 / §4.11）——同样逐个钉名字与类型。
    [Fact]
    public void D1_ContextPreview_has_exactly_four_fields_and_Diagnostics_has_exactly_eight_fields()
    {
        Assert.Equal(new[] { "Messages", "Sections", "SystemPrompt", "Tools" },
            typeof(ContextPreview).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal(typeof(string), typeof(ContextPreview).GetProperty("SystemPrompt")!.PropertyType);
        Assert.Equal(typeof(IReadOnlyList<Message>), typeof(ContextPreview).GetProperty("Messages")!.PropertyType);
        Assert.Equal(typeof(IReadOnlyList<ToolInfo>), typeof(ContextPreview).GetProperty("Tools")!.PropertyType);
        Assert.Equal(typeof(IReadOnlyList<SectionUsage>), typeof(ContextPreview).GetProperty("Sections")!.PropertyType);

        Assert.Equal(
            new[]
            {
                "ConfigSummary", "Crashes", "Environment", "LogTail", "PendingWriteCount",
                "RecentContextSnapshots", "ResourceDiagnostics", "UnresolvedQuarantineCount",
            },
            typeof(Diagnostics).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal(typeof(string), typeof(Diagnostics).GetProperty("Environment")!.PropertyType);
        Assert.Equal(typeof(string), typeof(Diagnostics).GetProperty("ConfigSummary")!.PropertyType);
        Assert.Equal(typeof(IReadOnlyList<CrashRecord>), typeof(Diagnostics).GetProperty("Crashes")!.PropertyType);
        Assert.Equal(typeof(IReadOnlyList<ResourceDiagnostic>), typeof(Diagnostics).GetProperty("ResourceDiagnostics")!.PropertyType);
        Assert.Equal(typeof(int), typeof(Diagnostics).GetProperty("PendingWriteCount")!.PropertyType);
        Assert.Equal(typeof(int), typeof(Diagnostics).GetProperty("UnresolvedQuarantineCount")!.PropertyType);
        Assert.Equal(typeof(IReadOnlyList<ModelContextSnapshot>), typeof(Diagnostics).GetProperty("RecentContextSnapshots")!.PropertyType);
        Assert.Equal(typeof(IReadOnlyList<string>), typeof(Diagnostics).GetProperty("LogTail")!.PropertyType);
    }

    // 24-b §4.4 的 7 字段（不是 24 §8.3.3 早期稿的 4 字段）：三个可空（ContextWindow / MaxOutputTokens / ThinkingLevels）+ 三个非空 string + Route。
    [Fact]
    public void D2_VirtualModelDefinition_has_7_fields()
        => Assert.Equal(7, typeof(VirtualModelDefinition)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance).Length);

    // D-269②：分类由 ResourceCatalog 的七个列表承担，ResourceBlob 无消费者 → 不建。
    [Fact]
    public void D3_ResourceBlob_does_not_exist()
        => Assert.Null(typeof(ResourceCatalog).Assembly.GetType("PiUnityAgent.Runtime.Types.ResourceBlob"));

    // P5.8（spec §4.11）拍板：PiSettings 5 字段（加 RetryPolicy，TODO #53 关）、HealthPolicy 4 字段
    // （"失败上限"MaxConsecutiveFailures 与"重启上限"MaxRestarts 是两件事，TODO #52 裁决）。
    [Fact]
    public void D4_PiSettings_has_5_HealthPolicy_has_4_and_WorldId_is_not_on_them()
    {
        Assert.Equal(5, typeof(PiSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance).Length);
        Assert.Equal(4, typeof(HealthPolicy).GetProperties(BindingFlags.Public | BindingFlags.Instance).Length);
        Assert.Null(typeof(PiSettings).GetProperty("WorldId"));   // D-265：WorldId 是存档级，在 ISessionHost 上
    }

    // P5.8 新加字段的默认值也是契约（spec §4.11）：失败上限 3；PiSettings 自带一份默认 RetryPolicy。
    [Fact]
    public void D4b_new_p5_8_defaults_are_pinned()
    {
        Assert.Equal(3, new HealthPolicy().MaxConsecutiveFailures);
        Assert.NotNull(new PiSettings().RetryPolicy);
        Assert.Equal(3, new PiSettings().HealthPolicy.MaxConsecutiveFailures);
    }

    // D5 到期（D-279）：ISessionStore 的成员由 P5.2 首次定义（spec §4.3 / TODO #16）——原来这条钉的是"零成员"，
    // 现在改写成"恰好这 6 个名字"。数量在 HostContractTests.SessionStore_has_6_members 钉；这里钉**名字**：
    // 把 Exists 改成 ExistsAsync、ReadAllAsync 改成 ReadAsync 都只动名字不动数量，只钉数量的话全绿。
    [Fact]
    public void D5_ISessionStore_declares_exactly_the_six_named_members()
        => Assert.Equal(
            new[] { "AppendAsync", "DeleteAsync", "Exists", "FlushAsync", "Location", "ReadAllAsync" },
            DeclaredMemberNames(typeof(ISessionStore)));

    // ═══ G · P5.8 形状新增 ═══

    // CustomMessageEntry 5 → 6 字段（spec §4.11）：新字段是 bool?（true = 投影跳过），原 5 个字段一个不许丢或改名。
    [Fact]
    public void G1_CustomMessageEntry_has_ExcludeFromContext_and_keeps_five_fields()
    {
        var names = typeof(CustomMessageEntry).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.Name is not "Id" and not "ParentId" and not "TimestampUtcTicks")
            .Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "Content", "CustomType", "Details", "Display", "ExcludeFromContext", "Summarizable" }, names);
        Assert.Equal(typeof(bool?), typeof(CustomMessageEntry).GetProperty("ExcludeFromContext")!.PropertyType);
    }

    // ═══ E · 签名而不是数量（欠账 5/6/7，Task 6/7/8）═══

    // IAgentSession 自己不声明任何成员；它暴露的接口集合恰好是这四样（GetInterfaces 含继承，
    // 是闭包而不是"直接基列表"——将来某个面继承了窄接口，这条变红是正确信号，不是假红）。
    [Fact]
    public void E1_IAgentSession_adds_no_members_and_exposes_exactly_four_base_interfaces()
    {
        Assert.Equal(0, MemberCount(typeof(IAgentSession)));
        Assert.Equal(
            new[] { typeof(IAgentSessionRead), typeof(IAgentSessionControl), typeof(IAgentSessionAdmin), typeof(IAsyncDisposable) }
                .OrderBy(t => t.FullName, StringComparer.Ordinal).ToArray(),
            typeof(IAgentSession).GetInterfaces().OrderBy(t => t.FullName, StringComparer.Ordinal).ToArray());
    }

    // 返 IDisposable 不是 IAsyncDisposable——退订是内存操作（19 A.3b）。
    [Fact]
    public void E2_Subscribe_signature()
    {
        var m = typeof(IAgentSessionRead).GetMethod("Subscribe")!;
        Assert.Equal(typeof(IDisposable), m.ReturnType);
        var ps = m.GetParameters();
        Assert.Equal(2, ps.Length);
        Assert.Equal(typeof(Action<AgentSessionEvent>), ps[0].ParameterType);
        Assert.Equal(typeof(IReadOnlyCollection<AgentSessionEventKind>), ps[1].ParameterType);
        Assert.Equal(NullabilityState.Nullable,
            new NullabilityInfoContext().Create(ps[1]).ReadState);   // 去掉 ? 靠这行才红
        Assert.Null(ps[1].DefaultValue);   // null = 订阅全部
    }

    // 18：DisposeAsync 声明在 Admin 上（与 IAsyncDisposable 同签名由 C# 合并，不是重复）。
    [Fact]
    public void E3_Admin_DisposeAsync_signature()
    {
        var m = typeof(IAgentSessionAdmin).GetMethod("DisposeAsync")!;
        Assert.Equal(typeof(ValueTask), m.ReturnType);
        Assert.Empty(m.GetParameters());
    }

    // D-276：IReadOnlySet 在 netstandard2.1 不存在，所以是 IReadOnlyCollection。
    [Fact]
    public void E4_GetRecentEntries_defaults()
    {
        var ps = typeof(IAgentSessionRead).GetMethod("GetRecentEntries")!.GetParameters();
        Assert.Equal(typeof(int), ps[0].ParameterType);
        Assert.Equal(50, (int)ps[0].DefaultValue!);
        Assert.Equal(typeof(IReadOnlyCollection<EntryKind>), ps[1].ParameterType);
        Assert.Equal(NullabilityState.Nullable,
            new NullabilityInfoContext().Create(ps[1]).ReadState);   // 去掉 ? 靠这行才红
        Assert.Null(ps[1].DefaultValue);
    }

    // 18 §二 L216-232：三个必填走位置参数，顺序不可换——两个相邻的 string 互换后编译完全合法，
    // 但 mod 按位置传参，SessionKey / SystemPrompt 写反要到运行时才看得出来。
    [Fact]
    public void E5_AgentSessionOptions_positional_order_and_types()
    {
        var ps = typeof(AgentSessionOptions).GetConstructors().Single().GetParameters();
        Assert.Equal(new[] { "SessionKey", "SystemPrompt", "Tools" }, ps.Select(p => p.Name).ToArray());
        Assert.Equal(new[] { typeof(string), typeof(string), typeof(IReadOnlyList<ITool>) },
            ps.Select(p => p.ParameterType).ToArray());
    }

    [Fact]
    public void E6_ISessionHost_member_names()
        => Assert.Equal(new[] { "CloseAllAsync", "DeleteAsync", "GetOrCreateSessionAsync", "SetWorldAsync", "WorldId" },
            DeclaredMemberNames(typeof(ISessionHost)));

    // D-257：key 是业务键（string），不是 StorageKey。参数名也是 API——mod 会写 GetOrCreateSessionAsync(key: ...)。
    [Fact]
    public void E7_GetOrCreateSession_business_key_is_a_string_named_key()
    {
        var ps = typeof(ISessionHost).GetMethod("GetOrCreateSessionAsync")!.GetParameters();
        Assert.Equal(typeof(string), ps[0].ParameterType);
        Assert.Equal("key", ps[0].Name);
        Assert.Equal(NullabilityState.Nullable,
            new NullabilityInfoContext().Create(ps[1]).ReadState);   // 去掉 ? 靠这行才红
    }

    // 15 §二：四样环境能力，属性名与类型都要对——Snapshot 是快照源，不是归档。
    [Fact]
    public void E8_IPiUnityHost_four_environment_properties()
    {
        var props = typeof(IPiUnityHost)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .ToDictionary(p => p.Name, p => p.PropertyType);
        Assert.Equal(4, props.Count);
        Assert.Equal(typeof(IFileStore), props["Files"]);
        Assert.Equal(typeof(ILlmTransport), props["Transport"]);
        Assert.Equal(typeof(IMainThread), props["MainThread"]);
        Assert.Equal(typeof(ISnapshotSource), props["Snapshot"]);
    }

    // 35 §七：8 注册 + 1 订阅 + 6 拦截 + 3 原语 + 1 只读。数量对但改了名字，同样会破 mod 的编译。
    [Fact]
    public void E9_IExtensionHost_19_member_names()
        => Assert.Equal(new[]
        {
            "AppendEntry", "GetCustomEntries", "InjectMessageAsync", "On", "OnAfterToolCall",
            "OnBeforeCompact", "OnBeforeNavigate", "OnBeforeToolCall", "OnCacheWarmingDecision",
            "OnThinkingLevelSelect", "RegisterCommand", "RegisterCompactionStrategy", "RegisterContextSection",
            "RegisterExactToolRepeatPolicy", "RegisterModelRouter", "RegisterPromptTemplate",
            "RegisterTool", "RegisterToolGuard", "Status",
        }, DeclaredMemberNames(typeof(IExtensionHost)));

    // 默认值也是契约：改成 false，mod 注册的工具一开始就不在工具集里，症状是"模型看不见工具"。
    [Fact]
    public void E10_optional_parameter_defaults()
    {
        static ParameterInfo Second(string method) => typeof(IExtensionHost).GetMethod(method)!.GetParameters()[1];
        Assert.True((bool)Second("RegisterTool").DefaultValue!);
        Assert.Equal(50, (int)Second("GetCustomEntries").DefaultValue!);
    }

    // Task 7 引入的注册面 / 拦截点 record——它们是 P5.7 的输入，字段被删或被并会改变扩展作者面对的模型。
    [Fact]
    public void E11_hook_and_registration_records_keep_their_field_counts()
    {
        static int P<T>() => typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance).Length;

        Assert.Equal(4, P<CommandDefinition>());            // Name / Description / ArgumentHint / Handler
        Assert.Equal(3, P<CustomEntrySnapshot>());          // EntryId / TimestampUtcTicks / Data
        Assert.Equal(5, P<ArtifactMeta>());                 // 36 §6.1
        Assert.Equal(6, P<CompactProposal>());
        Assert.Equal(2, P<CompactDecision>());              // Allow / Reason（Approve / Veto 是静态方法）
        Assert.Equal(5, P<NavigateProposal>());
        Assert.Equal(2, P<NavigateDecision>());
        Assert.Equal(4, P<CacheWarmingDecisionEvent>());    // 位置参数
        Assert.Equal(2, P<CacheWarmingDecisionEventResult>());    // 24-b 里没有形状，依据是 spec §4.7-3 的现判
    }

    // E6/E9 只钉名字——改返回类型/属性类型不会红。全签名串要逐条抄 25 个期望值（抄错一轮返工），
    // 所以只钉 review 点名的、最容易被"改回去"的这几处。
    [Fact]
    public void E12_high_risk_member_types()
    {
        static Type Ret(Type t, string m) => t.GetMethod(m)!.ReturnType;
        static Type Prop(Type t, string p) => t.GetProperty(p)!.PropertyType;

        Assert.Equal(typeof(string), Prop(typeof(ISessionHost), "WorldId"));               // D-257：不是 StorageKey
        Assert.Equal(typeof(Task), Ret(typeof(ISessionHost), "SetWorldAsync"));
        Assert.Equal(typeof(Task<IAgentSession>), Ret(typeof(ISessionHost), "GetOrCreateSessionAsync"));
        Assert.Equal(typeof(Task<bool>), Ret(typeof(ISessionHost), "DeleteAsync"));        // 返回"删掉了吗"
        Assert.Equal(typeof(Task), Ret(typeof(ISessionHost), "CloseAllAsync"));
        Assert.Equal(typeof(IDisposable), Ret(typeof(IExtensionHost), "On"));              // 退订是同步的内存操作
        Assert.Equal(typeof(AgentStatus), Prop(typeof(IExtensionHost), "Status"));
    }

    // ═══ F · 全仓扫描（原 Task 9 两条 + 欠账 8）═══

    [Fact]
    public void F1_Contract_summary_is_consistent()
    {
        Assert.Equal(55, MemberCount(typeof(IAgentSessionRead))
                       + MemberCount(typeof(IAgentSessionControl))
                       + MemberCount(typeof(IAgentSessionAdmin)));
        Assert.Equal(24, Enum.GetValues(typeof(AgentSessionEventKind)).Length);
        Assert.Equal(11, Enum.GetValues(typeof(EntryKind)).Length);
        Assert.Equal(19, MemberCount(typeof(IExtensionHost)));
        Assert.Equal(8, MemberCount(typeof(ITool)));
    }

    // D-279：零 class 只对 P5.0 成立（P5.1 起要写 SessionHost / AgentSession）。到期改写为
    // "Runtime 里不许出现 9 个 mod 实现面的实现"（D-280；P5.9 加第 8 个 IMainThreadTool，空标记接口；
    // P6.3 加第 9 个 ICommandRunner——mod 接命令系统，框架只用不实现）。
    // 这条的语义是保护 mod 的活不被搬进框架。
    // P6（spec §4.9 L151）：内置文件工具在 Runtime 内、internal、只经 BuiltinTools.Create 注册——是框架自有的
    // 合法 ITool 实现（不是把 mod 的活搬进框架），按专用命名空间豁免且只豁免 ITool；其余实现面仍不得出现。
    private const string BuiltinToolsNamespace = "PiUnityAgent.Runtime.Host.Assembly.BuiltinTools";

    private static bool IsBuiltinTool(Type type)
        => type.Namespace == BuiltinToolsNamespace && typeof(ITool).IsAssignableFrom(type);

    [Fact]
    public void F2_no_mod_implementation_surface_is_implemented_here()
    {
        var surfaces = new[]
        {
            typeof(ITool), typeof(IToolGuard), typeof(IContextSection),
            typeof(ICompactionStrategy), typeof(IPromptTemplate),
            typeof(IExactToolRepeatPolicy), typeof(IExtension),
            typeof(IMainThreadTool), typeof(ICommandRunner),
        };
        var offenders = typeof(IAgentSession).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract)
            .Where(t => surfaces.Any(s => s.IsAssignableFrom(t)))
            .Where(t => t != typeof(DefaultCompactionStrategy))   // P5.6：框架默认压缩策略（白名单之一）
            .Where(t => !IsBuiltinTool(t))                         // P6：BuiltinTools 命名空间的内置工具（仅 ITool）
            .Select(t => t.Name)
            .ToArray();
        Assert.Empty(offenders);
    }

    // 白名单只有两条：DefaultCompactionStrategy + BuiltinTools 命名空间的内置 ITool 实现；
    // 其余八个实现面继续留给 mod；往这里加名字要先改这条断言（P5.9：7 → 8；P6.3：8 → 9 个实现面；P6：+内置工具）。
    [Fact]
    public void F2_whitelist_contains_only_the_framework_default_strategy()
    {
        var surfaces = new[]
        {
            typeof(ITool), typeof(IToolGuard), typeof(IContextSection),
            typeof(ICompactionStrategy), typeof(IPromptTemplate),
            typeof(IExactToolRepeatPolicy), typeof(IExtension),
            typeof(IMainThreadTool), typeof(ICommandRunner),
        };
        var implementers = typeof(IAgentSession).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract)
            .Where(t => surfaces.Any(s => s.IsAssignableFrom(t)))
            .Where(t => !IsBuiltinTool(t))
            .Select(t => t.Name)
            .ToArray();
        Assert.Equal(new[] { "DefaultCompactionStrategy" }, implementers);

        // BuiltinTools 命名空间里的实现只允许是 ITool（不得碰其它实现面）。
        var builtinOffenders = typeof(IAgentSession).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && t.Namespace == BuiltinToolsNamespace)
            .SelectMany(t => surfaces.Where(s => s.IsAssignableFrom(t)))
            .Where(s => s != typeof(ITool))
            .Select(s => s.Name)
            .ToArray();
        Assert.Empty(builtinOffenders);
    }

    // D-277：接口的"默认体"是契约——有默认体 = 可选实现，没有 = 必选。
    // 逐个 IsAbstract 只保护 ReconcileAsync；这条扫描保护"别处又冒出第二个 DIM"（那也是 ① 层的决定）。
    [Fact]
    public void F3_only_ITool_ReconcileAsync_is_a_default_interface_method()
    {
        var dims = typeof(ITool).Assembly.GetTypes()
            .Where(t => t.IsInterface)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => !m.IsAbstract)
            .Select(m => m.DeclaringType!.Name + "." + m.Name)
            .ToArray();
        Assert.Equal(new[] { "ITool.ReconcileAsync" }, dims);
    }
}
