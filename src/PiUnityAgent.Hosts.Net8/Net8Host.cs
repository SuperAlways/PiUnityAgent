using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Host;
using UnityLlmTransport;

namespace PiUnityAgent.Hosts.Net8;

/// <summary>net8 默认宿主：<see cref="HostCore"/> 的子类，未注入传输时用 <see cref="HttpClientTransport"/>（默认选项）；
/// 并实现 <see cref="ISecretProtector"/>（Windows DPAPI，CurrentUser 作用域）。</summary>
/// <remarks>
/// <para><c>Files</c> / <c>Transport</c> / <c>MainThread</c> / <c>Snapshot</c>、<c>Pump()</c>（先主线程队列后帧泵）、
/// 帧泵注册与 <c>WorldGeneration</c> 全部继承自 <see cref="HostCore"/>。</para>
/// <para>默认传输不触网：只有真正经 <c>Transport.SendAsync</c> 发请求时才会建连接；测试 / 生产可注入
/// <see cref="IStreamingHttpTransport"/>（如进程内 <c>MockTransport</c>）。</para>
/// <para><b>凭据保护</b>：只在 Windows 上用 DPAPI（<c>ProtectedData.Protect(UTF8(plaintext), null, CurrentUser)</c>
/// → base64，<c>Unprotect</c> 反之）；非 Windows 或 DPAPI 抛异常一律返回 <c>null</c>（= 该宿主没有加密能力，
/// 凭据只留内存、不落明文盘）。</para>
/// </remarks>
public sealed class Net8Host : HostCore, ISecretProtector
{
    /// <summary>以存档根目录构造 net8 宿主（默认 <see cref="HttpClientTransport"/>），或注入传输 / 主线程 / 快照委托。</summary>
    /// <param name="rootDirectory">存档根目录（非空）。</param>
    /// <param name="transport">底层流式 HTTP 传输；<c>null</c> → <c>new HttpClientTransport(new HttpClientTransportOptions())</c>。</param>
    /// <param name="mainThread">主线程编组实现；<c>null</c> → <see cref="QueueMainThread"/>。</param>
    /// <param name="capture">拍快照委托；<c>null</c> → 委托返回 <c>null</c> 结果。</param>
    /// <exception cref="ArgumentException"><paramref name="rootDirectory"/> 为 <c>null</c> 或空串。</exception>
    public Net8Host(
        string rootDirectory,
        IStreamingHttpTransport? transport = null,
        IMainThread? mainThread = null,
        Func<CancellationToken, Task<object?>>? capture = null)
        : base(rootDirectory, transport ?? new HttpClientTransport(new HttpClientTransportOptions()), mainThread, capture)
    {
    }

    /// <summary>用 DPAPI（CurrentUser）加密凭据明文并转 base64；<c>null</c> / 非 Windows / DPAPI 抛 → <c>null</c>。</summary>
    public string? Protect(string plaintext)
    {
        if (plaintext is null || NormalizePlatform() is null) return null;

        try
        {
            var bytes = Encoding.UTF8.GetBytes(plaintext);
            var protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(protectedBytes);
        }
        catch
        {
            // 约定：失败 = 没有加密能力 → null（调用方据此不落盘，绝不降级成明文）。
            return null;
        }
    }

    /// <summary>用 DPAPI（CurrentUser）还原 base64 密文为明文；<c>null</c> / 非 Windows / 非法密文 → <c>null</c>。</summary>
    public string? Unprotect(string protectedText)
    {
        if (protectedText is null || NormalizePlatform() is null) return null;

        try
        {
            var protectedBytes = Convert.FromBase64String(protectedText);
            var bytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            // 非法 base64 / 换机器 / 换用户 / 密文损坏：一律当「解不开」处理。
            return null;
        }
    }

    // 平台闸：DPAPI 只在 Windows 上有；非 Windows 返回 null（= 该宿主没有加密能力）。
    // 返回值本身没有业务含义，调用方只判 null；集中在这里免得两个方法各写各的平台判断。
    private static string? NormalizePlatform()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return "windows";
    }
}
