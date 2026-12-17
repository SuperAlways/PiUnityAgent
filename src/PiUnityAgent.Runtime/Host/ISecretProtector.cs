namespace PiUnityAgent.Runtime.Host;

// P6 新增的宿主可选接缝（spec §4.11）：凭据串的保护 / 还原（DPAPI / AES-GCM…）。
// 成员数：2（P6SeamShapeTests 钉住）。
// 不挂在 IPiUnityHost 上（4 属性不动）、不动四子接口成员数（8/1/3/1）——宿主"可以不实现"：
// 不实现（或 Protect 返回 null）→ 凭据只留内存，绝不把明文 key 写盘（auth.json 不落 / 旧内容保持不动）。

/// <summary>宿主可自愿实现的凭据保护器：把凭据串加密成可落盘文本，并能还原。</summary>
/// <remarks>
/// <para><see cref="Protect"/> 返回可落盘的密文（如 base64），<see cref="Unprotect"/> 把密文还原成明文。
/// 任一步失败、或该平台没有加密能力 → 返回 <c>null</c>（约定：<c>null</c> = 该宿主没有加密能力 / 失败，不抛异常）。</para>
/// <para><b>不实现时的语义</b>：宿主不实现本接口，或 <see cref="Protect"/> 返回 <c>null</c>
/// → 凭据<b>只留内存</b>（<c>SessionHost</c> 不持久化凭据，不把明文 key 落 <c>auth.json</c>）。</para>
/// </remarks>
public interface ISecretProtector
{
    /// <summary>保护凭据明文；返回可落盘的密文，无加密能力 / 失败 → <c>null</c>。</summary>
    string? Protect(string plaintext);

    /// <summary>还原密文为明文；输入非法 / 失败 → <c>null</c>。</summary>
    string? Unprotect(string protectedText);
}
