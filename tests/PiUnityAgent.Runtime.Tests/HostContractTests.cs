using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>四子接口的成员账（D-280 的 7 个 mod 实现面扫描在 ContractShapeDebtTests.F2，不在这里重复）。</summary>
public sealed class HostContractTests
{
    [Fact]
    public void FileStore_has_7_members() => Assert.Equal(7, ContractShapeTests.MemberCount(typeof(IFileStore)));

    [Fact]
    public void LlmTransport_has_1_member() => Assert.Equal(1, ContractShapeTests.MemberCount(typeof(ILlmTransport)));

    [Fact]
    public void MainThread_has_3_members() => Assert.Equal(3, ContractShapeTests.MemberCount(typeof(IMainThread)));

    [Fact]
    public void SnapshotSource_has_1_member() => Assert.Equal(1, ContractShapeTests.MemberCount(typeof(ISnapshotSource)));
}
