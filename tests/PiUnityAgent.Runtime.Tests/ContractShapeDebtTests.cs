using System.Reflection;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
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

    // ═══ A · AgentStatus 的 31 个字段（欠账 1，Task 2）═══

    // 只数个数抓不到"改回 bool"或"重命名一个字段"——两者都还是 31。这里逐个钉名字。
    // 排序用 Ordinal（不随 culture 变），下面这个数组已按 Ordinal 排好。
    private static readonly string[] AgentStatusFields =
    {
        "ActiveToolNames", "AutoCompactionEnabled", "AutoRetryEnabled", "ConsecutiveFailures",
        "ContextPercent", "ContextTokens", "ContextWindow", "CurrentTool",
        "HasPendingCommandOutput", "IsCommandRunning", "IsCompacting", "IsRetrying",
        "LastError", "LastHeartbeatTicks", "LastUsedModel", "ModelName",
        "ModelScope", "NextRetryAtTicks", "PendingInjectedCount", "PendingMessageCount",
        "PendingWriteCount", "Phase", "ProviderName", "QueuePolicy",
        "ResourceErrorCount", "RetryAttempt", "SessionKey", "ThinkingLevel",
        "TurnIndex", "UnresolvedQuarantineCount", "WorldGeneration",
    };

    [Fact]
    public void A1_AgentStatus_has_exactly_these_31_field_names()
    {
        var actual = typeof(AgentStatus).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is not null)
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(AgentStatusFields, actual);
    }

    [Fact]
    public void A2_AgentStatus_high_risk_field_types()
    {
        static Type T(string name) => typeof(AgentStatus).GetProperty(name)!.PropertyType;

        Assert.Equal(typeof(int), T("ResourceErrorCount"));      // 24-b §3.4：int，不是 bool（D-267①）
        Assert.Equal(typeof(int?), T("ContextTokens"));          // null = 未知
        Assert.Equal(typeof(int?), T("ContextPercent"));
        Assert.Equal(typeof(long), T("LastHeartbeatTicks"));     // ticks 一律 long
        Assert.Equal(typeof(long?), T("NextRetryAtTicks"));
        Assert.Equal(typeof(string), T("SessionKey"));           // D-256：业务键是 string，不是类型
        Assert.Equal(typeof(IReadOnlyList<ModelRef>), T("ModelScope"));
        Assert.Equal(typeof(IReadOnlyList<string>), T("ActiveToolNames"));
        Assert.Equal(typeof(QueuePolicy), T("QueuePolicy"));
    }

    // ═══ B · entry 的默认值语义（欠账 2，Task 3）═══

    // PropertyType 对 string 与 string? 都是 string——可空性要读 nullability 元数据才分得出。
    [Fact]
    public void B1_SessionEntry_ParentId_is_nullable()
    {
        var p = typeof(SessionEntry).GetProperty("ParentId")!;
        Assert.Equal(typeof(string), p.PropertyType);
        Assert.Equal(NullabilityState.Nullable, new NullabilityInfoContext().Create(p).ReadState);
    }

    // D-237：空串是无效切点（20 §6.4 的起算点会静默算错）。"没有默认值"本身就是契约。
    // 反射读不到字段初始化器，只能构造出来看——CompactionEntry 没有位置参数，new() 直接可用。
    [Fact]
    public void B2_CompactionEntry_FirstKeptEntryId_has_no_default()
        => Assert.Null(new CompactionEntry().FirstKeptEntryId);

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

    // TODO #39 / #36：形状文档没给，本层只冻结"这个名字存在且没有字段"。
    // 给它们补字段就是替 P5.x 拍板——这条断言让"顺手补一个字段"在 review 里无法溜过去。
    [Fact]
    public void D1_ContextPreview_and_Diagnostics_are_empty_records()
    {
        Assert.Empty(typeof(ContextPreview).GetProperties(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(Diagnostics).GetProperties(BindingFlags.Public | BindingFlags.Instance));
    }

    // 24-b §4.4 的 7 字段（不是 24 §8.3.3 早期稿的 4 字段）：四个可空 + Route 必填。
    [Fact]
    public void D2_VirtualModelDefinition_has_7_fields()
        => Assert.Equal(7, typeof(VirtualModelDefinition)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance).Length);

    // D-269②：分类由 ResourceCatalog 的七个列表承担，ResourceBlob 无消费者 → 不建。
    [Fact]
    public void D3_ResourceBlob_does_not_exist()
        => Assert.Null(typeof(ResourceCatalog).Assembly.GetType("PiUnityAgent.Runtime.Types.ResourceBlob"));

    // D-268⑦：HealthPolicy 三个字段（"失败上限"与"重启上限"是同一件事，收为 MaxRestarts）。
    [Fact]
    public void D4_PiSettings_has_4_HealthPolicy_has_3_and_WorldId_is_not_on_them()
    {
        Assert.Equal(4, typeof(PiSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance).Length);
        Assert.Equal(3, typeof(HealthPolicy).GetProperties(BindingFlags.Public | BindingFlags.Instance).Length);
        Assert.Null(typeof(PiSettings).GetProperty("WorldId"));   // D-265：WorldId 是存档级，在 ISessionHost 上
    }

    // TODO #16：会话存储的实现面只冻结名字，成员由 P5.2 的 JsonlSessionStore 定。
    // 用 DoesNotContain 而不是 !Any 的 Empty——与 ContractShapeTests 里四个空子接口的写法一致（xUnit2029）。
    [Fact]
    public void D5_ISessionStore_is_empty()
        => Assert.DoesNotContain(
            typeof(ISessionStore).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            m => m is MethodInfo { IsSpecialName: false } or PropertyInfo);

    // ═══ E · 签名而不是数量（欠账 5/6/7，Task 6/7/8）═══

    // IAgentSession 自己不声明任何成员（只是三面的组合 + IAsyncDisposable）。
    [Fact]
    public void E1_IAgentSession_adds_no_members_and_has_four_direct_bases()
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
        Assert.Equal(2, P<CacheWarmingDecisionEventResult>());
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

    // ⚠️ record 在 IL 里也是 class（sealed record → IsClass=true, IsAbstract=false），
    //    必须用编译器生成的 EqualityContract（protected）把它们区别出来，否则会把
    //    11 个 entry + AgentStatus + 全部 DTO 都当成"class 实现"。
    [Fact]
    public void F2_no_class_implementations_in_runtime_assembly()
    {
        static bool IsRecord(Type t) =>
            t.GetProperty("EqualityContract", BindingFlags.NonPublic | BindingFlags.Instance) is not null;

        var offenders = typeof(IAgentSession).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && !IsRecord(t))   // static class 是 abstract+sealed，自动排除
            .Where(t => t.Namespace is not null
                     && t.Namespace.StartsWith("PiUnityAgent.Runtime")
                     && t.Name != "IsExternalInit")
            .ToArray();
        Assert.Empty(offenders);   // 只有 polyfill 允许是 class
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
