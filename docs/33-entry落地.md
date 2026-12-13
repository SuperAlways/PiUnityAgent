# 33 · 11 种 entry 落地：判据链走查 + 五个发现

> **这一步的性质**：**不是「设计」也不是「抄」——是按 `32` 的判据链，把 `20` §4 的需求翻译成能编译的 C#。**
> **代码**：`src/PiUnityAgent.Runtime/Entries/`（14 个文件）
> **验证**：`Runtime.Tests` 5 个 · `Ai.Tests` 1232 个 · `Core.Tests` 98 个，**全绿**。

---

## 一、判据链走查（`32` §三）

| Q | 问题 | 答案 | 依据 |
|---|---|---|---|
| **Q1** | 我们的需求要 11 种 entry 吗？ | **要，全搬，一个字段都不加** | `20` §4——**需求层**，含两场撤销讨论（`custom_message` 不并 / `session_info` 不砍） |
| **Q2** | 哪一类？ | **混合**：<br>· 11 种的**字段** = ① 直通<br>· **公共字段** = ② 形态改<br>· 判别符实现 = ③ 写法 | `30` 的四分法 |
| **Q3** | C# 怎么写？ | **两层多态**：`FileEntry`（根，含 header）→ `SessionEntry`（中间抽象，11 种）+ `JsonPolymorphic` | Pi.NET `SessionEntries.cs:28-98` |
| **Q4** | 和 pi 冲突吗？ | **两处**：`Timestamp`（我们 long / pi string）、`CompactionEntry` 的字段数与第 7 个字段名 | `20` §2.3 / pi `session-manager.ts:91` |

**Q1 在最前面**——`20` §4 的两场讨论证明「要不要有」是判断，不是抄。

---

## 二、形态：两层多态

```csharp
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(SessionHeader), "session")]
[JsonDerivedType(typeof(MessageEntry), "message")]
// … 共 12 个
public abstract record FileEntry { }

public abstract record SessionEntry : FileEntry
{
    public required string  Id                { get; init; }   // 8 位 hex
    public required string? ParentId          { get; init; }   // null = 根
    public required long    TimestampUtcTicks { get; init; }
}
```

**为什么是两层而不是一层**：

| | 一层（`FileEntry` 直接派生 12 种） | 两层 |
|---|---|---|
| 公共字段放哪 | 只能重复或用接口 | **`SessionEntry` 持有三个公共字段** |
| `SessionHeader` 与其他 11 种的关系 | 平级 | **header 是文件头，不是 entry**——它没有 `parentId` / `timestamp` |

**Pi.NET 的注释也是这么说的**：

> TS 的 `SessionEntry` 是按 `type` 字段判别的联合；端口用 `FileEntry`（根，含 header）与 `SessionEntry`（中间抽象，11 个条目类型）**两层多态表**表达。

---

## 三、三处与 Pi.NET 的有意差异

| 字段 | `20` 要求 | Pi.NET | 我们的处置 | 理由 |
|---|---|---|---|---|
| `Id` | `required string`（8 位 hex） | `string?` | **required** | Pi.NET 可空是为了 v1→v2 迁移；我们不做迁移 |
| `ParentId` | `required string?` | `string?` | **required** | 同上 |
| **`Timestamp`** | **`long TimestampUtcTicks`** | **`string Timestamp`** | **long** | `20` §2.3 的对照表：13 字节 vs 24 字节、整数比较 vs 字符串比较、时区天然 UTC |
| `Data` / `Details` | — | `object?` | **`JsonNode?`** | 配 `AppendEntry(string, JsonNode)`（`24` §六） |
| `WithTree` | — | 有 | **不带** | v1→v2 迁移用，薄切片不需要 |

---

## 四、五个发现

### 发现 1 · `20` §4 的「六字段」是错的

**核 pi `session-manager.ts:91-104`：`CompactionEntry` 是 7 个字段**：

```typescript
summary / firstKeptEntryId / tokensBefore / details? / usage? / fromHook? / systemMessage?
```

**`20` §4 写「照搬（六字段）」——少算了一个。**

### 发现 2 · `20` §6 的 `SystemBase` 是错的

**pi 原名是 `systemMessage`**，`20` §6 的投影表写成了 `SystemBase`。

**两处已回写 `20`**（标注 2026-12-13 更正）。

> **这类错误只有「真的写一遍」才会暴露**——文档里写错一个字段名，读文档的人不会发现。

### 发现 3 · `Ai.Types.Message` 缺多态序列化

**`Message` 是 abstract record，但没有任何 JSON 特性**——反序列化直接抛：

```
NotSupportedException : Deserialization of interface or abstract types is not supported.
Type 'PiUnityAgent.Ai.Types.Message'. Path: $.message
```

**而 `MessageContent` 早就有 `MessageContentJsonConverter`**——**`Message` 漏了。**

**补法**（4 行特性，不改语义）：

```csharp
[JsonPolymorphic(TypeDiscriminatorPropertyName = "role")]
[JsonDerivedType(typeof(SystemMessage), "system")]
[JsonDerivedType(typeof(UserMessage), "user")]
[JsonDerivedType(typeof(AssistantMessage), "assistant")]
[JsonDerivedType(typeof(ToolResultMessage), "toolResult")]
public abstract record Message
{
    [JsonIgnore] public abstract string Role { get; }
    public required long Timestamp { get; init; }
}
```

**验证**：`Ai.Tests` 1232 个全绿——**没破坏任何现有行为**。

### 发现 4 · `required` 与 `WhenWritingNull` 冲突（**最容易踩的坑**）

```csharp
private static readonly JsonSerializerOptions Json = new()
{
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,   // ← 这行
};
```

**症状**：`Append` 写出 2 行，`LoadAll` 只读回 1 条。

**原因**：`ParentId` 是 `required string?`——`null` 被 `WhenWritingNull` 省略后，**反序列化时 `required` 属性缺失 → `JsonException` → 被"跳过坏行"吞掉**。

**修复**：**去掉全局 `DefaultIgnoreCondition`**。真正可选的字段各自带 `[JsonIgnore(Condition = WhenWritingNull)]`，不受影响。

**与 pi 一致**：TS 恒写 `parentId`（Pi.NET 的注释明确说了这点）。

### 发现 5 · netstandard2.1 的三处随机数 API 限制

```csharp
// ① RandomNumberGenerator.GetBytes 是【实例】方法（静态版 .NET 6+）
// ② 返回 void，不是 byte[]（.NET Core 2.0+ 才返回数组）
// ③ 没有 Convert.ToHexString（.NET 5+）
var bytes = new byte[4];
using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
var id = string.Concat(bytes.Select(b => b.ToString("x2")));
```

**加上之前的 `IsExternalInit`——netstandard2.1 已经踩了 4 个 API 缺口**。

---

## 五、验证

| 项目 | 结果 |
|---|---|
| `Runtime.Tests` | **5 / 5** ✅（新增：父链、判别符往返、半行跳过） |
| `Ai.Tests` | **1232 / 1232** ✅（`Message` 加多态后没破坏任何东西） |
| `Core.Tests` | **98 / 98** ✅ |

**新增的两个测试**：

| 测试 | 断言什么 |
|---|---|
| `Entries_form_a_parent_chain` | `parentId` 串成链，根为 `null` |
| `Polymorphic_round_trip_keeps_the_discriminator` | 落盘有 `type` 判别符，读回类型正确 |

---

## 六、没做的

| 项 | 为什么 |
|---|---|
| 10 种 entry 的**投影** | `Projection` 目前只处理 `message`；`20` §6 的投影表待补（`compaction` 产 2 条、`custom_message` 转 user、`context_edit` 省略目标…） |
| `SessionHeader.Version` | 不做 v1→v2 迁移 |
| `ContextEditReplacement.Content` 的具体形态 | pi 是 `ContextEditableContent`，薄切片用 `JsonNode` 占位 |
| `AppendEntry` 写 `custom` | `20` §4.6 的预写日志要等工具那一层 |

**下一步的自然选择**：**补投影**（`20` §6 的表）——因为 entry 已经能落盘了，但没有投影就只是"存了"。

---

## 七、一句话

> **这一步看起来是「抄 Pi.NET 的 11 个 record」，实际上做了三件事：**
>
> **① 按 `20` §4 的需求判「要不要」（Q1）；**
> **② 按 Pi.NET 的两层多态定「怎么写」（Q3）；**
> **③ 核出 `20` 的两处错误、补上 `Ai` 的一个缺口、踩过一个 STJ 的坑。**
>
> **第 ③ 件事只有真的写一遍才会发生。**
