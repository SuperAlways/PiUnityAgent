using System;
using System.Text;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Runtime.Tests;

// P6 Task 15：加密凭据测试夹具（spec §4.11）。
// - WorkspaceHost：有存档根（IWorkspaceRootSource）但**不**实现 ISecretProtector → 凭据只留内存、不落 auth.json。
// - ProtectedWorkspaceHost：存档根 + 保护器都实现 → SessionHost 默认 ModelRuntime 走 EncryptedCredentialStore。
// - TestSecretProtector：可逆的内存保护器（"enc:" + base64(UTF8)），畸形容错返回 null。

/// <summary><see cref="IPiUnityHost"/> + <see cref="IWorkspaceRootSource"/>（<b>不</b>实现 <see cref="ISecretProtector"/>）。</summary>
/// <remarks>四属性转给内部 <see cref="TestHost"/>（都是内存实现）；<see cref="WorkspaceRoot"/> 原样返回构造时给的路径。</remarks>
public sealed class WorkspaceHost : IPiUnityHost, IWorkspaceRootSource
{
    private readonly TestHost _inner = new TestHost();
    private readonly string _root;

    /// <summary><paramref name="root"/> 作为 <see cref="WorkspaceRoot"/> 原样返回（不检查目录是否存在）。</summary>
    public WorkspaceHost(string root)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
    }

    /// <inheritdoc />
    public IFileStore Files => _inner.Files;

    /// <inheritdoc />
    public ILlmTransport Transport => _inner.Transport;

    /// <inheritdoc />
    public IMainThread MainThread => _inner.MainThread;

    /// <inheritdoc />
    public ISnapshotSource Snapshot => _inner.Snapshot;

    /// <inheritdoc />
    public string? WorkspaceRoot => _root;
}

/// <summary>
/// <see cref="IPiUnityHost"/> + <see cref="IWorkspaceRootSource"/> + <see cref="ISecretProtector"/>：
/// <see cref="SessionHost"/> 的默认 <c>ModelRuntime</c> 据此选 <c>EncryptedCredentialStore</c>。
/// </summary>
/// <remarks>四属性转给内部 <see cref="TestHost"/>；<see cref="Protect"/> / <see cref="Unprotect"/> 委托注入的保护器。</remarks>
public sealed class ProtectedWorkspaceHost : IPiUnityHost, IWorkspaceRootSource, ISecretProtector
{
    private readonly TestHost _inner = new TestHost();
    private readonly string _root;
    private readonly ISecretProtector _protector;

    /// <summary><paramref name="root"/> 是存档根；<paramref name="protector"/> 是凭据保护器。</summary>
    public ProtectedWorkspaceHost(string root, ISecretProtector protector)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    /// <inheritdoc />
    public IFileStore Files => _inner.Files;

    /// <inheritdoc />
    public ILlmTransport Transport => _inner.Transport;

    /// <inheritdoc />
    public IMainThread MainThread => _inner.MainThread;

    /// <inheritdoc />
    public ISnapshotSource Snapshot => _inner.Snapshot;

    /// <inheritdoc />
    public string? WorkspaceRoot => _root;

    /// <inheritdoc />
    public string? Protect(string plaintext) => _protector.Protect(plaintext);

    /// <inheritdoc />
    public string? Unprotect(string protectedText) => _protector.Unprotect(protectedText);
}

/// <summary>测试用可逆保护器：<c>Protect(p) = "enc:" + base64(UTF8(p))</c>，<c>Unprotect</c> 反向。</summary>
/// <remarks>非 <c>enc:</c> 前缀 / 畸形 base64 → <c>null</c>（与 <see cref="ISecretProtector"/> 的「失败 = null，不抛」一致）。</remarks>
public sealed class TestSecretProtector : ISecretProtector
{
    private const string Prefix = "enc:";

    /// <inheritdoc />
    public string? Protect(string plaintext)
        => plaintext is null ? null : Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

    /// <inheritdoc />
    public string? Unprotect(string protectedText)
    {
        if (protectedText is null || !protectedText.StartsWith(Prefix, StringComparison.Ordinal)) return null;

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(protectedText.Substring(Prefix.Length)));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
