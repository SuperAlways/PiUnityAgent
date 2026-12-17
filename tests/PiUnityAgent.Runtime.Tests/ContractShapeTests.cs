using System.Reflection;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>契约形状断言：枚举基数 + AgentStatus / ModelRef 的存值与派生计数 + 11 种 entry + 24 种事件的 payload。</summary>
public sealed class ContractShapeTests
{
    [Fact]
    public void EventKind_has_24_values()
        => Assert.Equal(24, Enum.GetValues(typeof(AgentSessionEventKind)).Length);

    [Fact]
    public void EntryKind_has_11_values()
        => Assert.Equal(11, Enum.GetValues(typeof(EntryKind)).Length);

    [Fact]
    public void ReloadScope_has_three_flags()
    {
        var values = Enum.GetValues(typeof(ReloadScope)).Cast<ReloadScope>()
            .Where(v => v != ReloadScope.All).ToArray();
        Assert.Equal(3, values.Length);
    }

    [Fact]
    public void AgentStatus_has_33_stored_properties()
    {
        var props = typeof(AgentStatus).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite || p.SetMethod is not null)
            .Count();
        Assert.Equal(33, props);
    }

    [Fact]
    public void AgentStatus_has_3_derived_properties()
    {
        var derived = typeof(AgentStatus).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is null).ToArray();
        Assert.Equal(3, derived.Length);
        Assert.Contains(derived, p => p.Name == "IsIdle");
        Assert.Contains(derived, p => p.Name == "IsStreaming");
        Assert.Contains(derived, p => p.Name == "HasUnresolvedQuarantine");
    }

    [Fact]
    public void ModelRef_is_value_type_with_two_parts()
    {
        Assert.True(typeof(ModelRef).IsValueType);
        var r = new ModelRef("anthropic", "claude-3-5");
        Assert.Equal("anthropic/claude-3-5", r.ToDisplayString());
    }

    [Fact]
    public void SessionEntry_has_11_derived_types()
    {
        var derived = typeof(SessionEntry).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(SessionEntry)) && !t.IsAbstract)
            .ToArray();
        Assert.Equal(11, derived.Length);
    }

    [Fact]
    public void SessionEntry_base_has_three_members()
    {
        var props = typeof(SessionEntry).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(3, props.Length);
        Assert.True(typeof(SessionEntry).GetProperty("ParentId")!.PropertyType == typeof(string));
    }

    [Fact]
    public void CompactionEntry_FirstKeptEntryId_is_required_non_nullable()
    {
        var p = typeof(CompactionEntry).GetProperty("FirstKeptEntryId")!;
        Assert.Equal(typeof(string), p.PropertyType);   // 不是 string?
        // PropertyType 对 string 与 string? 都是 string——可空性要读 nullability 元数据才分得出。
        Assert.Equal(NullabilityState.NotNull, new NullabilityInfoContext().Create(p).ReadState);
    }

    [Fact]
    public void Every_event_kind_has_a_payload_type()
    {
        var asm = typeof(AgentSessionEvent).Assembly;
        var missing = new List<string>();
        foreach (AgentSessionEventKind kind in Enum.GetValues(typeof(AgentSessionEventKind)))
        {
            var name = kind + "Payload";
            // RunEnded / EntryAppended / CompactionEnded / CrashDetected / HealthChanged 用既有 DTO
            var reused = new[] { "RunEnded", "EntryAppended", "CompactionEnded", "CrashDetected", "HealthChanged" };
            if (reused.Contains(kind.ToString())) continue;
            if (asm.GetType("PiUnityAgent.Runtime.Events." + name) is null) missing.Add(name);
        }
        Assert.Empty(missing);
    }

    [Fact]
    public void Payload_count_is_19_plus_5_reused()
    {
        var payloads = typeof(AgentSessionEvent).Assembly.GetTypes()
            .Where(t => t.Name.EndsWith("Payload") && t.Namespace == "PiUnityAgent.Runtime.Events")
            .ToArray();
        Assert.Equal(19, payloads.Length);
    }

    // —— Task 5：剩余 DTO（四个文件）——

    [Theory]
    [InlineData(typeof(HistoryQuery))]
    [InlineData(typeof(HistoryPage))]
    [InlineData(typeof(ForkPoint))]
    [InlineData(typeof(ContextUsage))]
    [InlineData(typeof(SessionStats))]
    [InlineData(typeof(RunResult))]
    [InlineData(typeof(AbortResult))]
    [InlineData(typeof(QueuedTrigger))]
    [InlineData(typeof(InjectedMessage))]
    [InlineData(typeof(NavigateOptions))]
    [InlineData(typeof(CompactionResult))]
    [InlineData(typeof(CompactionOutput))]
    [InlineData(typeof(ToolInfo))]
    [InlineData(typeof(ToolInvocation))]
    [InlineData(typeof(ResourceCatalog))]
    [InlineData(typeof(ModelInfo))]
    [InlineData(typeof(GenerationParams))]
    [InlineData(typeof(ModelChangeOutcome))]
    [InlineData(typeof(VirtualModelDefinition))]
    [InlineData(typeof(ModelContextSnapshot))]
    [InlineData(typeof(StorageKey))]
    [InlineData(typeof(ContextPreview))]
    [InlineData(typeof(Diagnostics))]
    public void Type_exists(Type t) => Assert.NotNull(t);

    [Fact]
    public void ToolInfo_has_11_properties()
        => Assert.Equal(11, typeof(ToolInfo).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is not null).Count());

    [Fact]
    public void ToolInfo_ParameterSchema_is_JsonObject()
        => Assert.Equal(typeof(System.Text.Json.Nodes.JsonObject),
            typeof(ToolInfo).GetProperty("ParameterSchema")!.PropertyType);

    // 24-b §4.3 / 19 A.4d：6 字段。P5.0 终审发现它是唯一一处"24-b 有、代码没有"的类型
    // （39 曾误记"Ai 的 Retry.cs 直接用"，那份形状是 Enabled/MaxRetries/BaseDelayMs/MaxAgentDelayMs）。
    // 补上之后 RetryableError 才有消费者；PiSettings 要不要加它这一个是 P5.1 的事（TODO #53）。
    [Fact]
    public void RetryPolicy_has_6_fields_with_4_retryable_errors_by_default()
    {
        Assert.Equal(6, typeof(RetryPolicy)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance).Length);

        var p = new RetryPolicy();
        Assert.True(p.Enabled);
        Assert.Equal(3, p.MaxAttempts);
        // 默认集是"语义默认"：正好这四类，不多不少（AuthError / BadRequest / NotFound 故意不在枚举里）。
        Assert.Equal(
            new[] { RetryableError.RateLimit, RetryableError.ServerError,
                    RetryableError.Timeout, RetryableError.NetworkError }.OrderBy(e => e),
            p.RetryOn.OrderBy(e => e));
    }

    // —— Task 6：三面接口（23 / 23 / 9）——

    // DeclaredOnly 是必须的：不带它会连 object 的 ToString / Equals / GetHashCode / GetType 一起数进来。
    // 只数方法（排除属性访问器 IsSpecialName）与属性本身，不数构造函数 / 字段 / 事件。
    internal static int MemberCount(Type t) =>
        t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
         .Count(m => m is MethodInfo { IsSpecialName: false } or PropertyInfo);

    [Fact] public void Read_has_23() => Assert.Equal(23, MemberCount(typeof(IAgentSessionRead)));

    [Fact] public void Control_has_23() => Assert.Equal(23, MemberCount(typeof(IAgentSessionControl)));

    [Fact] public void Admin_has_9() => Assert.Equal(9, MemberCount(typeof(IAgentSessionAdmin)));

    [Fact] public void Total_is_55() => Assert.Equal(55,
        MemberCount(typeof(IAgentSessionRead)) + MemberCount(typeof(IAgentSessionControl)) + MemberCount(typeof(IAgentSessionAdmin)));

    [Fact] public void RunToolAsync_is_on_Control()
        => Assert.NotNull(typeof(IAgentSessionControl).GetMethod("RunToolAsync"));

    // —— Task 7：实现面接口（8 / 8 / 2 / 19 / 3）——

    [Fact] public void ITool_has_8() => Assert.Equal(8, MemberCount(typeof(ITool)));

    // 成员数抓不到"默认体被删"——抽象方法同样是 MemberInfo，删掉函数体 ITool 仍是 8 个成员。
    // ReconcileAsync 的默认体是契约本身（D-277：可选 → 必选是 ① 层的决定），本 task 期间它已回归过一次。
    [Fact] public void ITool_ReconcileAsync_has_a_default_body()
        => Assert.False(typeof(ITool).GetMethod("ReconcileAsync")!.IsAbstract);

    [Fact] public void IToolContext_has_8() => Assert.Equal(8, MemberCount(typeof(IToolContext)));

    [Fact] public void IExtension_has_2() => Assert.Equal(2, MemberCount(typeof(IExtension)));

    [Fact] public void IExtensionHost_has_19() => Assert.Equal(19, MemberCount(typeof(IExtensionHost)));

    [Fact] public void IArtifactStore_has_3() => Assert.Equal(3, MemberCount(typeof(IArtifactStore)));

    // brief 的 5 条计数断言之外补的两条：其余 6 个实现面的成员数也是契约（Task 7 的成员账），
    // 以及 ICommandContext = IToolContext + SetActiveTools + SetModel（24 §8.3.2 / D-197）这条改造。
    [Fact]
    public void Other_implement_surfaces_have_their_documented_counts()
    {
        Assert.Equal(1, MemberCount(typeof(IToolGuard)));
        Assert.Equal(4, MemberCount(typeof(IContextSection)));
        Assert.Equal(3, MemberCount(typeof(IContextSectionContext)));
        Assert.Equal(2, MemberCount(typeof(ICompactionStrategy)));
        Assert.Equal(5, MemberCount(typeof(IPromptTemplate)));
        Assert.Equal(3, MemberCount(typeof(IExactToolRepeatPolicy)));
    }

    [Fact]
    public void ICommandContext_is_IToolContext_plus_two()
    {
        Assert.True(typeof(IToolContext).IsAssignableFrom(typeof(ICommandContext)));
        Assert.Equal(2, MemberCount(typeof(ICommandContext)));   // SetActiveTools + SetModel，8 个共用成员靠继承
    }

    [Fact]
    public void All_15_implementation_and_narrow_interfaces_exist()
    {
        var names = new[] { "ITool","IToolContext","IContextSection","IContextSectionContext",
                            "ICompactionStrategy","IPromptTemplate","IToolGuard","IExactToolRepeatPolicy",
                            "IArtifactStore","IExtension","IExtensionHost",
                            "IModelCatalog","ICredentialStore","IModelCatalogAdmin","ILlmGateway" };
        var asm = typeof(ITool).Assembly;
        var missing = names.Where(n => asm.GetType("PiUnityAgent.Runtime.Contracts." + n) is null);
        Assert.Empty(missing);
    }

    // —— Task 8：Host 层（options 3 位置 + 9 init = 12 字段 / ISessionHost 5 / 4 属性 / 4 子接口）——

    // 只有三个必填是位置参数（18 §二 L216-232）：可选九项是 init 属性，mod 只写自己关心的那一项。
    [Fact] public void AgentSessionOptions_has_3_positional_parameters()
        => Assert.Equal(3, typeof(AgentSessionOptions).GetConstructors().Single()
            .GetParameters().Length);

    // 3 位置参数（SessionKey / SystemPrompt / Tools）+ 9 个 init 属性 = 12 字段（P6.3 加第 12 个 CommandRunner，spec §5）。
    // 位置参数同样生成 get/init 属性，所以 12 是全部字段、9 是"可选的那九个"——两个数都要钉住，
    // 只钉 3 的话把某个 init 属性换成第 4 个位置参数仍然全绿（那就又回到"补位"的坏形状）。
    [Fact]
    public void AgentSessionOptions_has_12_fields_total()
    {
        var props = typeof(AgentSessionOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is not null).ToArray();
        Assert.Equal(12, props.Length);                    // 1–12 全部
        Assert.Equal(9, props.Select(p => p.Name)
            .Except(new[] { "SessionKey", "SystemPrompt", "Tools" }).Count());   // 4–12
        Assert.Contains(props, p => p.Name == "DisplayName");
        Assert.Equal(typeof(string), props.Single(p => p.Name == "DisplayName").PropertyType);

        // 第 12 个是 ICommandRunner?（P6.3 spec §4.10 / §5）：null = 没有命令系统 → 不注册 run_command。
        // ICommandRunner 与 ICommandRunner? 的 PropertyType 都是 ICommandRunner——可空性要读 nullability 元数据。
        var commandRunner = props.Single(p => p.Name == "CommandRunner");
        Assert.Equal(typeof(ICommandRunner), commandRunner.PropertyType);
        Assert.Equal(NullabilityState.Nullable, new NullabilityInfoContext().Create(commandRunner).ReadState);
    }

    // 可选项的"没指定"是 null，不是空串（18 §二 L232）——PropertyType 对 string 与 string? 都是 string，
    // 可空性要读 nullability 元数据才分得出（同 CompactionEntry_FirstKeptEntryId 的做法）。
    [Fact]
    public void DisplayName_and_SaveRoot_are_nullable_strings()
    {
        foreach (var name in new[] { "DisplayName", "SaveRoot" })
        {
            var p = typeof(AgentSessionOptions).GetProperty(name)!;
            Assert.Equal(typeof(string), p.PropertyType);
            Assert.Equal(NullabilityState.Nullable, new NullabilityInfoContext().Create(p).ReadState);
        }
    }

    [Fact] public void ISessionHost_has_5() => Assert.Equal(5, MemberCount(typeof(ISessionHost)));

    [Fact] public void ISessionHost_has_WorldId_and_SetWorldAsync()
    {
        Assert.NotNull(typeof(ISessionHost).GetProperty("WorldId"));
        Assert.NotNull(typeof(ISessionHost).GetMethod("SetWorldAsync"));
    }

    [Fact] public void IPiUnityHost_has_4_properties() => Assert.Equal(4,
        typeof(IPiUnityHost).GetProperties(BindingFlags.Public|BindingFlags.Instance|BindingFlags.DeclaredOnly).Length);

    // P5.0 的这一条锁的是"四个子接口还没有成员"（24-b §五 当时判"没有 pi 依据，不编"）。
    // P5.1 按 TestHost 的需要补了 12 个成员 → 到期改写（D-279 的到期规则）。
    // 成员的**数量**由 HostContractTests 钉；这里只钉"它们是 IPiUnityHost 的属性类型"。
    [Fact]
    public void Four_host_sub_interfaces_are_still_the_property_types()
    {
        var props = typeof(IPiUnityHost)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .ToDictionary(p => p.Name, p => p.PropertyType);
        Assert.Equal(typeof(IFileStore), props["Files"]);
        Assert.Equal(typeof(ILlmTransport), props["Transport"]);
        Assert.Equal(typeof(IMainThread), props["MainThread"]);
        Assert.Equal(typeof(ISnapshotSource), props["Snapshot"]);
    }
}
