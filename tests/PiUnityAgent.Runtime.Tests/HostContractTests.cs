using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>四子接口 + 会话存储的成员账（D-280 的 7 个 mod 实现面扫描在 ContractShapeDebtTests.F2，不在这里重复）。</summary>
public sealed class HostContractTests
{
    // P5.2 给 IFileStore 加了第 8 个：FlushAsync（关键条目 fsync 要一条能穿透到磁盘的通道）。
    // 7 → 8 是 spec §5 明列的加成员，不是放宽谓词——**不许**写成 ≥7（D-279）。
    [Fact]
    public void FileStore_has_8_members() => Assert.Equal(8, ContractShapeTests.MemberCount(typeof(IFileStore)));

    // T22 的形状锁：ISessionStore 的 6 个成员是 P5.2 首次定义（spec §4.3 / 39 §三之二 的 D5 行授权）。
    // 加成员 = 改契约；改这条断言必须记 DECISIONS，且不许放宽成"≥6"（D-279）。
    [Fact]
    public void SessionStore_has_6_members() => Assert.Equal(6, ContractShapeTests.MemberCount(typeof(ISessionStore)));

    [Fact]
    public void LlmTransport_has_1_member() => Assert.Equal(1, ContractShapeTests.MemberCount(typeof(ILlmTransport)));

    [Fact]
    public void MainThread_has_3_members() => Assert.Equal(3, ContractShapeTests.MemberCount(typeof(IMainThread)));

    [Fact]
    public void SnapshotSource_has_1_member() => Assert.Equal(1, ContractShapeTests.MemberCount(typeof(ISnapshotSource)));
}
