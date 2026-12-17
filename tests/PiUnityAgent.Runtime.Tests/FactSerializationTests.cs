using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>文件行的形状与往返：12 个判别串逐字对 + <see cref="FileEntry"/> 零字段 + JSONL 读写（spec §9.2）。</summary>
public class FactSerializationTests
{
    // T3：12 个判别串逐字对——不是"能往返"，是"写出来的字面量对"
    [Fact]
    public void Every_derived_type_serializes_with_the_exact_discriminator()
    {
        // 12 个实例按 Entries/EntryKinds.cs 的字段逐个造（顺序与 FileEntry 的 [JsonDerivedType] 一致）。
        // SessionHeader 的 Version 必填 1。
        var cases = new (string Type, FileEntry Sample)[]
        {
            ("session", new SessionHeader { Version = 1, Id = "s1", WorldId = "w1", Key = "yaolao/chat" }),
            ("message", new MessageEntry
            {
                Id = "e1",
                ParentId = "e0",
                TimestampUtcTicks = 1,
                Message = new UserMessage { Content = MessageContent.From("药老，在吗？"), Timestamp = 1 },
            }),
            ("thinking_level_change", new ThinkingLevelChangeEntry
            {
                Id = "e2", ParentId = "e1", TimestampUtcTicks = 2, ThinkingLevel = "high",
            }),
            ("model_change", new ModelChangeEntry
            {
                Id = "e3", ParentId = "e2", TimestampUtcTicks = 3, Provider = "anthropic", ModelId = "claude-sonnet-4",
            }),
            ("usage", new UsageEntry
            {
                Id = "e4",
                ParentId = "e3",
                TimestampUtcTicks = 4,
                Kind = "cache_warm",
                Provider = "anthropic",
                Model = "claude-sonnet-4",
                Usage = new Usage { Input = 10, Output = 20, TotalTokens = 30 },
            }),
            ("compaction", new CompactionEntry
            {
                Id = "e5",
                ParentId = "e4",
                TimestampUtcTicks = 5,
                Summary = "前情提要",
                FirstKeptEntryId = "e1",
                TokensBefore = 1000,
            }),
            ("branch_summary", new BranchSummaryEntry
            {
                Id = "e6", ParentId = "e5", TimestampUtcTicks = 6, FromId = "e1", Summary = "另一条线", FromHook = true,
            }),
            ("custom", new CustomEntry
            {
                Id = "e7",
                ParentId = "e6",
                TimestampUtcTicks = 7,
                CustomType = "yaolao.flags",
                Data = JsonNode.Parse("{\"met\":true}"),
            }),
            ("custom_message", new CustomMessageEntry
            {
                Id = "e8",
                ParentId = "e7",
                TimestampUtcTicks = 8,
                CustomType = "yaolao.note",
                Content = MessageContent.From("提示"),
                Display = true,
                Summarizable = false,
            }),
            ("context_edit", new ContextEditEntry
            {
                Id = "e9",
                ParentId = "e8",
                TimestampUtcTicks = 9,
                TargetId = "e1",
                Replacement = new ContextEditReplacement { Content = JsonNode.Parse("{\"text\":\"改写\"}")! },
            }),
            ("label", new LabelEntry
            {
                Id = "ea", ParentId = "e9", TimestampUtcTicks = 10, TargetId = "e1", Label = "第三章",
            }),
            ("session_info", new SessionInfoEntry
            {
                Id = "eb", ParentId = "ea", TimestampUtcTicks = 11, Name = "药老线",
            }),
        };

        foreach (var (type, sample) in cases)
            Assert.Contains("\"type\":\"" + type + "\"", EntrySerializer.Serialize(sample));
    }

    [Fact]
    public void FileEntry_has_zero_fields_and_12_derived_types()
    {
        // 零字段：Assert.Empty 而不是 Assert.Equal(0, ...Length)——xUnit2013 会把后者报成警告，
        // 而"build 0 警告"是硬约束。两者断言的是同一件事：根上一个属性都没有。
        Assert.Empty(typeof(FileEntry).GetProperties());

        // 两层多态：根的直接子类只有两个——中间抽象 SessionEntry 与 SessionHeader（它是文件行，不是 entry）。
        // 简报原来写 GetTypes().Count(t => t.BaseType == typeof(FileEntry)) == 12，只能数到这两个，
        // 因为 11 种 entry 的 BaseType 是 SessionEntry 而不是根；12 要按"根名下的非抽象后代"数。
        Assert.Equal(2, typeof(FileEntry).Assembly.GetTypes()
            .Count(t => t.BaseType == typeof(FileEntry)));
        Assert.Equal(12, typeof(FileEntry).Assembly.GetTypes()
            .Count(t => t != typeof(FileEntry) && typeof(FileEntry).IsAssignableFrom(t) && !t.IsAbstract));
    }

    [Fact]
    public void Wire_names_are_camel_case_and_carry_no_duplicate_role()
    {
        var line = EntrySerializer.Serialize(new MessageEntry
        {
            TimestampUtcTicks = 99,   // 与嵌套 message 的 timestamp(1764) 不同值：证明根上那条来自本属性
            Message = new UserMessage { Timestamp = 1764L, Content = MessageContent.From("药老") },
        });

        Assert.Contains("\"parentId\":", line);          // camelCase，不是 "ParentId"
        Assert.DoesNotContain("\"ParentId\"", line);
        Assert.DoesNotContain("\"Role\"", line);         // 判别符已经有 role
        Assert.Contains("药老", line);                   // 中文不转义

        // 顶层线名只认根对象的键：Assert.Contains("\"timestamp\":", line) 会被嵌套 message 里的
        // Message.Timestamp 满足——删掉 [JsonPropertyName("timestamp")] 后它仍然绿（review 变异 2 实测），
        // 所以解析成 JsonDocument 只查根上的键名与值。
        using (var doc = JsonDocument.Parse(line))
        {
            var root = doc.RootElement;
            Assert.True(root.TryGetProperty("timestamp", out var timestamp));
            Assert.Equal(99L, timestamp.GetInt64());
            Assert.False(root.TryGetProperty("timestampUtcTicks", out _));
        }
    }

    // ═══ T2 / T4 / T5 / T6 / T17 / T18 / T19：JSONL 的读写往返（spec §4.4） ═══
    // 一律是 MemoryFileStore + JsonlSessionStore 的真实组合，两侧都是实现、都不是 mock：
    // 用 mock 测"我把参数传下去了"证明不了文件里那行读得回来。

    private const string SessionPath = "World_w1/sessions/yaolao_chat.jsonl";

    private static SessionHeader Header(long createdAtUtcTicks = 1764000000000L) => new SessionHeader
    {
        Version = 1,
        Id = "8f3a7c21",
        WorldId = "w1",
        Key = "yaolao/chat",
        CreatedAtUtcTicks = createdAtUtcTicks,
        ParentSessionId = null,
    };

    // 12 个样本 = 11 种 entry（message 给两个：user + assistant），每个字段都给非默认值
    // （D-274 的口径：默认值 = "没填"，用默认值验往返等于验"没丢"）。
    // 两个例外照实说：MessageContent 用 Text 而不是 Blocks——Blocks 里的 IReadOnlyList 是引用相等，
    // 整对象 Assert.Equal 一定红；那不是序列化的错，是 record 的相等语义（详见每条断言上的注释）。
    // 第 12 个样本（AssistantMessage，终审 M1）专门补这一课：Content 本来就是 IReadOnlyList，
    // 无论如何都会撞上同一个相等语义，所以它在断言里逐块比，不整对象比。
    private static (string Type, FileEntry Sample)[] TwelveSamples() => new (string, FileEntry)[]
    {
        ("message", new MessageEntry
        {
            Id = "e001", ParentId = "e000", TimestampUtcTicks = 1764000000001L,
            Message = new UserMessage { Content = MessageContent.From("药老，在吗？"), Timestamp = 1764000000002L },
        }),
        ("thinking_level_change", new ThinkingLevelChangeEntry
        {
            Id = "e002", ParentId = "e001", TimestampUtcTicks = 1764000000003L, ThinkingLevel = "high",
        }),
        ("model_change", new ModelChangeEntry
        {
            Id = "e003", ParentId = "e002", TimestampUtcTicks = 1764000000004L,
            Provider = "anthropic", ModelId = "claude-sonnet-4",
        }),
        ("usage", new UsageEntry
        {
            Id = "e004", ParentId = "e003", TimestampUtcTicks = 1764000000005L,
            Kind = "cache_warm", Provider = "anthropic", Model = "claude-sonnet-4",
            Usage = new Usage
            {
                Input = 10, Output = 20, CacheRead = 3, CacheWrite = 4, CacheWrite1h = 5,
                Reasoning = 6, TotalTokens = 30,
                Cost = new UsageCost { Input = 0.1, Output = 0.2, CacheRead = 0.03, CacheWrite = 0.04, Total = 0.37, TotalFromProvider = true },
            },
            Note = "缓存预热",
        }),
        ("compaction", new CompactionEntry
        {
            Id = "e005", ParentId = "e004", TimestampUtcTicks = 1764000000006L,
            Summary = "前情提要", FirstKeptEntryId = "e001", TokensBefore = 12345L,
            SystemMessage = new SystemMessage { Content = MessageContent.From("系统提示"), Timestamp = 1764000000007L },
            FromHook = true,
            UsageStats = new Usage { Input = 1, Output = 2, TotalTokens = 3 },
        }),
        ("branch_summary", new BranchSummaryEntry
        {
            Id = "e006", ParentId = "e005", TimestampUtcTicks = 1764000000008L,
            FromId = "e001", Summary = "另一条线", FromHook = true,
            UsageStats = new Usage { Input = 7, Output = 8, TotalTokens = 15 },
        }),
        ("custom", new CustomEntry
        {
            Id = "e007", ParentId = "e006", TimestampUtcTicks = 1764000000009L,
            CustomType = "yaolao.flags", Data = JsonNode.Parse("{\"met\":true}"),
        }),
        ("custom_message", new CustomMessageEntry
        {
            Id = "e008", ParentId = "e007", TimestampUtcTicks = 1764000000010L,
            CustomType = "yaolao.note", Content = MessageContent.From("提示"), Display = true, Summarizable = false,
        }),
        ("context_edit", new ContextEditEntry
        {
            Id = "e009", ParentId = "e008", TimestampUtcTicks = 1764000000011L,
            TargetId = "e001",
            Replacement = new ContextEditReplacement { Content = JsonNode.Parse("{\"text\":\"改写\"}")! },
        }),
        ("label", new LabelEntry
        {
            Id = "e00a", ParentId = "e009", TimestampUtcTicks = 1764000000012L, TargetId = "e001", Label = "第三章",
        }),
        ("session_info", new SessionInfoEntry
        {
            Id = "e00b", ParentId = "e00a", TimestampUtcTicks = 1764000000013L, Name = "药老线",
        }),
        // 第 12 个：AssistantMessage 是 P5.2 之前从没序列化过的那个形态（D-283 的原话），
        // 而它的 6 个 required 字段正是 `39` 的验收④（`31` 发现 1）。Content 走**数组形态**（不是 From(string)
        // 的字符串形态），Usage / StopReason / Api / Provider / Model 全给非默认值。
        ("message", new MessageEntry
        {
            Id = "e00c", ParentId = "e00b", TimestampUtcTicks = 1764000000014L,
            Message = new AssistantMessage
            {
                Timestamp = 1764000000015L,
                Content = new ContentBlock[] { new TextContent { Text = "在，药老。" } },
                Api = "anthropic-messages",
                Provider = "anthropic",
                Model = "claude-sonnet-4",
                Usage = new Usage
                {
                    Input = 11, Output = 22, CacheRead = 33, CacheWrite = 44,
                    CacheWrite1h = 55, Reasoning = 66, TotalTokens = 77,
                    Cost = new UsageCost
                    {
                        Input = 0.11, Output = 0.22, CacheRead = 0.33, CacheWrite = 0.44,
                        Total = 0.55, TotalFromProvider = false,
                    },
                },
                StopReason = StopReason.ToolUse,
                ResponseModel = "claude-sonnet-4-20250514",
                ResponseId = "msg_01",
            },
        }),
    };

    [Fact]
    public async Task All_11_entry_kinds_round_trip_field_by_field()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var samples = TwelveSamples();

        await store.AppendAsync(Header(), CancellationToken.None);
        foreach (var (_, sample) in samples) await store.AppendAsync(sample, CancellationToken.None);

        var read = await store.ReadAllAsync(CancellationToken.None);

        // 读回来是"header + 12 个样本"（11 种 entry，message 两种），顺序 = 文件顺序（20 §5.2：排序靠物理顺序，不靠 id）。
        Assert.Equal(13, read.Count);
        Assert.IsType<SessionHeader>(read[0]);
        Assert.Equal(0, store.LastSkippedLineCount);

        for (var i = 0; i < samples.Length; i++)
        {
            var expected = samples[i].Sample;
            var actual = read[i + 1];

            // 判别符读回同一类型——比 Assert 字符串强：它证明的是"type 认回来了"，不是"我写对了字面量"。
            Assert.Equal(expected.GetType(), actual.GetType());

            switch (expected)
            {
                // JsonNode 没有值相等（Equals 是引用相等），整对象比一定红——这两个类型逐字段比，
                // 节点按 ToJsonString() 比（成员顺序由写入顺序决定，往返一次不变）。
                case CustomEntry custom:
                {
                    var got = Assert.IsType<CustomEntry>(actual);
                    Assert.Equal(custom.CustomType, got.CustomType);
                    Assert.Equal(custom.Data!.ToJsonString(), got.Data!.ToJsonString());
                    break;
                }

                case ContextEditEntry edit:
                {
                    var got = Assert.IsType<ContextEditEntry>(actual);
                    Assert.Equal(edit.TargetId, got.TargetId);
                    Assert.Equal(edit.Replacement!.Content.ToJsonString(), got.Replacement!.Content.ToJsonString());
                    break;
                }

                // AssistantMessage（第 12 个样本）：`Content` 是 IReadOnlyList，record 的相等语义是按引用比
                // ——整对象比一定红，而那不是"哪一位丢了"的信号。所以逐字段比：Content 逐块、其余五个
                // required 字段（Usage / StopReason / Api / Provider / Model）按值比。这是 `39` 验收④的那条。
                case MessageEntry { Message: AssistantMessage assistant }:
                {
                    var got = Assert.IsType<MessageEntry>(actual);
                    var wire = Assert.IsType<AssistantMessage>(got.Message);

                    Assert.Equal(assistant.Content.Count, wire.Content.Count);
                    for (var b = 0; b < assistant.Content.Count; b++)
                    {
                        var expectedBlock = Assert.IsType<TextContent>(assistant.Content[b]);
                        var actualBlock = Assert.IsType<TextContent>(wire.Content[b]);
                        Assert.Equal(expectedBlock.Text, actualBlock.Text);
                    }

                    Assert.Equal(assistant.Timestamp, wire.Timestamp);
                    Assert.Equal(assistant.Api, wire.Api);
                    Assert.Equal(assistant.Provider, wire.Provider);
                    Assert.Equal(assistant.Model, wire.Model);
                    Assert.Equal(assistant.Usage, wire.Usage);            // 含嵌套 UsageCost，record 逐字段
                    Assert.Equal(assistant.StopReason, wire.StopReason);   // 枚举走 wire 串（StopReasonJsonConverter）
                    Assert.Equal(assistant.ResponseModel, wire.ResponseModel);
                    Assert.Equal(assistant.ResponseId, wire.ResponseId);
                    break;
                }

                // 其余 9 种：record 的值相等会把该类型的**每一个**字段都比一遍（含嵌套 Message / Usage）。
                // 这比手写 11 段字段断言更难漏：加字段不改测试，字段丢了就红。
                default:
                    Assert.Equal(expected, actual);
                    break;
            }
        }
    }

    [Fact]
    public async Task Header_is_the_first_line_and_round_trips()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var header = new SessionHeader
        {
            Version = 1,
            Id = "8f3a7c21",
            WorldId = "world_01",
            Key = "yaolao/chat",
            CreatedAtUtcTicks = 1764000000123L,
            ParentSessionId = "parent-0001",
        };

        await store.AppendAsync(header, CancellationToken.None);
        await store.AppendAsync(new LabelEntry
        {
            Id = "e001", ParentId = null, TimestampUtcTicks = 1764000000456L, TargetId = "e001", Label = "第一章",
        }, CancellationToken.None);

        var read = await store.ReadAllAsync(CancellationToken.None);

        // header 是 ReadAllAsync 的**第一个元素**（ISessionStore 故意不另开 ReadHeader，spec §4.3）。
        var first = Assert.IsType<SessionHeader>(read[0]);
        Assert.Equal(header.Version, first.Version);
        Assert.Equal(header.Id, first.Id);
        Assert.Equal(header.WorldId, first.WorldId);
        Assert.Equal(header.Key, first.Key);
        Assert.Equal(header.CreatedAtUtcTicks, first.CreatedAtUtcTicks);
        Assert.Equal(header.ParentSessionId, first.ParentSessionId);

        // "第一个元素"还不够：文件的第一行字面量必须是它（读侧不看行号，写侧可能把它写到别处去）。
        var firstLine = files.Snapshot()[SessionPath].Split('\n')[0];
        Assert.StartsWith("{\"type\":\"session\"", firstLine);
    }

    [Fact]
    public async Task Half_line_at_tail_is_skipped_and_counted()
    {
        var files = new MemoryFileStore();

        // 绕过 store 手写：模拟"崩在写一半"——行尾 \n 才是 commit point（28 §4.0.1），没写完的那截就是半行。
        var entryLine = EntrySerializer.Serialize(new LabelEntry
        {
            Id = "e001", ParentId = null, TimestampUtcTicks = 1764000000001L, TargetId = "e001", Label = "第一章",
        });
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Header()), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, entryLine, CancellationToken.None);
        await files.AppendLineAsync(SessionPath, entryLine.Substring(0, entryLine.Length / 2), CancellationToken.None);

        var store = new JsonlSessionStore(files, SessionPath);
        var read = await store.ReadAllAsync(CancellationToken.None);

        Assert.Equal(2, read.Count);                       // header + 那条完整的 entry
        Assert.Equal(1, store.LastSkippedLineCount);
        // 摘要只有行号 + 原因，**不含行内容**（行内容可能是玩家对话，诊断包要给作者看，21 §4.2）。
        Assert.Single(store.LastSkippedSummaries);
        Assert.Equal("L3: JsonException", store.LastSkippedSummaries[0]);
    }

    [Fact]
    public async Task Broken_line_in_the_middle_keeps_everything_else()
    {
        var files = new MemoryFileStore();
        Func<int, string> good = id => EntrySerializer.Serialize(new LabelEntry
        {
            Id = "e00" + id, ParentId = null, TimestampUtcTicks = 1764000000000L + id, TargetId = "e001", Label = "第" + id + "章",
        });

        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Header()), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, good(1), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, good(2), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, "{\"type\":\"message\",\"id\":", CancellationToken.None);   // 半行：JsonException
        await files.AppendLineAsync(SessionPath, "{}", CancellationToken.None);                            // 合法 JSON、缺 type：NotSupportedException
        await files.AppendLineAsync(SessionPath, good(3), CancellationToken.None);

        var store = new JsonlSessionStore(files, SessionPath);
        var read = await store.ReadAllAsync(CancellationToken.None);

        // 中间行坏的待遇是"跳过 + 计数"（20 §1.4：丢一条比整段打不开好），后面那条必须还在。
        Assert.Equal(4, read.Count);                       // header + 3 条完整的
        Assert.Equal(2, store.LastSkippedLineCount);

        // 摘要写的是**这次实际吞掉的异常类型**，不是写死的 "JsonException"：
        // 半行/坏 JSON → JsonException；`{}`（手改丢了 type，20 §2.2 最常见的坏法）→ NotSupportedException。
        // 这条断言就是 review I-2 的钉：改回固定串，第二项立刻红。
        Assert.Equal(
            new[] { "L4: JsonException", "L5: NotSupportedException" },
            store.LastSkippedSummaries);
        Assert.Equal("e003", ((SessionEntry)read[3]).Id);
    }

    [Fact]
    public async Task Reading_a_file_that_does_not_exist_returns_empty_and_does_not_throw()
    {
        // "没有文件"与"空文件"是两件事（20 §12.3）：前者返回空列表、不抛，后者抛 InvalidDataException。
        // 这条分支是懒创建的要害——删掉 `if (!Exists) return ...`，新会话第一次读就会走到"没有 header"那里抛。
        var store = new JsonlSessionStore(new MemoryFileStore(), "World_w1/sessions/none.jsonl");

        Assert.False(store.Exists);
        Assert.Empty(await store.ReadAllAsync(CancellationToken.None));
        Assert.Equal(0, store.LastSkippedLineCount);
        Assert.False(store.Exists);   // 读完之后仍然是不存在（缓存的答案不许被读操作改写）
    }

    [Fact]
    public async Task Exists_asks_the_underlying_store_only_once()
    {
        // 缓存（_exists / _written）的守卫：把 I-1 的"一生问一次"钉住。删掉缓存、或删掉 append 里的
        // `_written = true;`、或删掉 DeleteAsync 里那两行重置，这条都会红（变异实测见报告 §十三）。
        var files = new RecordingFileStore();
        var store = new JsonlSessionStore(files, "World_w1/sessions/k.jsonl");

        _ = store.Exists; _ = store.Exists; _ = store.Exists;
        Assert.Equal(1, files.CountOf("exists"));

        await store.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("药老，在吗？"), Timestamp = 1 },
        }, CancellationToken.None);

        // 值也要断：只断调用次数的话，"append 之后缓存失效、退回初始的 false" 这种错法照样全绿
        // （初始三次问盘已经把 _exists 钉成 false，不会再产生一次调用）。
        Assert.True(store.Exists);
        Assert.Equal(1, files.CountOf("exists"));   // 写过就不必再问盘

        await store.DeleteAsync(CancellationToken.None);
        Assert.False(store.Exists);                  // 删后必须立刻为假
        Assert.Equal(1, files.CountOf("exists"));    // 也不必再问盘
    }

    [Fact]
    public async Task Invalid_header_throws_InvalidDataException()
    {
        // ① 第一行是 {"type":"message",...}（一条 entry，不是 header）：那一行本身合法，但**不是会话文件的 header**。
        var files = new MemoryFileStore();
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(new MessageEntry
        {
            Id = "e001", ParentId = null, TimestampUtcTicks = 1764000000000L,
            Message = new UserMessage { Content = MessageContent.From("药老，在吗？"), Timestamp = 1764000000000L },
        }), CancellationToken.None);
        var store = new JsonlSessionStore(files, SessionPath);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAllAsync(CancellationToken.None));

        // ② type 对、Version 不是 1（将来的格式）：本版不认，同样拒绝——20 §1.2 "从 1 开始带版本号"就是为了这一天。
        const string otherPath = "World_w1/sessions/other.jsonl";
        var future = new MemoryFileStore();
        await future.AppendLineAsync(otherPath, EntrySerializer.Serialize(new SessionHeader
        {
            Version = 2, Id = "s2", WorldId = "w1", Key = "yaolao/chat",
        }), CancellationToken.None);
        var futureStore = new JsonlSessionStore(future, otherPath);
        await Assert.ThrowsAsync<InvalidDataException>(() => futureStore.ReadAllAsync(CancellationToken.None));

        // ③ 文件在、但一行内容都没有：没有 header 就不是会话文件。与"文件不存在"（返回空列表）是两件事——
        // 后者是"没有"，前者是"有但坏了"（20 §12.3 的那条分界线）。
        const string emptyPath = "World_w1/sessions/empty.jsonl";
        var empty = new MemoryFileStore();
        await empty.WriteAllTextAsync(emptyPath, string.Empty, CancellationToken.None);
        var emptyStore = new JsonlSessionStore(empty, emptyPath);
        await Assert.ThrowsAsync<InvalidDataException>(() => emptyStore.ReadAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Key_is_sanitized_and_cannot_escape_the_sessions_dir()
    {
        static bool Allowed(char c)
            => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';

        var sanitized = JsonlSessionStore.Sanitize("../../etc/passwd");

        Assert.All(sanitized, c => Assert.True(Allowed(c), "Sanitize 放过了 [" + c + "]（只许 [A-Za-z0-9_-]）"));
        Assert.DoesNotContain("..", sanitized);
        Assert.DoesNotContain('/', sanitized);
        Assert.DoesNotContain('\\', sanitized);

        // 两个具体形态：斜杠变下划线（已知风险：a/b 与 a_b 撞同一个文件，20 §1.2 说读回以 header 的 Key 为准），
        // 非 ASCII 一律替掉——"药老" 不能进文件名。
        Assert.Equal("_yaolao_chat", JsonlSessionStore.Sanitize("/yaolao/chat"));
        Assert.Equal("__", JsonlSessionStore.Sanitize("药老"));

        // 真正的证明：把产物拼成相对路径喂回 IFileStore，它的 ".." 防线没被触发（触发就是 ArgumentException）。
        var files = new MemoryFileStore();
        var path = "World_w1/sessions/" + sanitized + ".jsonl";
        var store = new JsonlSessionStore(files, path);
        await store.AppendAsync(Header(), CancellationToken.None);
        Assert.True(await files.ExistsAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task Timestamps_round_trip_as_unix_milliseconds()
    {
        const long ms = 1764000000123L;   // 2025-11-24 前后的某一毫秒
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);

        await store.AppendAsync(Header(ms), CancellationToken.None);
        await store.AppendAsync(new LabelEntry
        {
            Id = "e001", ParentId = null, TimestampUtcTicks = ms, TargetId = "e001", Label = "第一章",
        }, CancellationToken.None);

        var read = await store.ReadAllAsync(CancellationToken.None);
        Assert.Equal(ms, ((SessionHeader)read[0]).CreatedAtUtcTicks);
        Assert.Equal(ms, ((SessionEntry)read[1]).TimestampUtcTicks);

        // 毫秒 ≠ ticks：DateTime.Now.Ticks 是 6.3e17 量级，这里 1.7e12——差 5 个数量级。
        // 这条断言的意义：把 ToUnixTimeMilliseconds() 换成 UtcNow.Ticks，值会变、这条红。
        Assert.NotEqual(ms, DateTime.Now.Ticks);
        Assert.Equal(2025, DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.Year);   // 不是 new DateTime(ms) 的 0001 年

        // 线上那个键就叫 timestamp（20 §1.3），不是 timestampUtcTicks——名字换过，camelCase 策略覆盖不到。
        using (var doc = JsonDocument.Parse(files.Snapshot()[SessionPath].Split('\n')[1]))
        {
            var root = doc.RootElement;
            Assert.Equal(ms, root.GetProperty("timestamp").GetInt64());
            Assert.False(root.TryGetProperty("timestampUtcTicks", out _));
        }
    }

    [Fact]
    public async Task Critical_entries_trigger_flush_ordinary_ones_do_not()
    {
        // 记录型 IFileStore（本文件的私有嵌套类）：只记方法名，行为全部转发给 MemoryFileStore。
        var files = new RecordingFileStore();
        var store = new JsonlSessionStore(files, SessionPath);

        // tool_pending / tool_dispatched 决定"派发没派发"（23 §四的恢复判据），丢了就是把"不确定"误判成"确定"。
        await store.AppendAsync(new CustomEntry { Id = "e001", CustomType = "tool_pending" }, CancellationToken.None);
        Assert.Contains("flush", files.Calls);

        files.Calls.Clear();
        await store.AppendAsync(new CustomEntry { Id = "e002", CustomType = "tool_dispatched" }, CancellationToken.None);
        Assert.Contains("flush", files.Calls);

        // 普通消息只追加、走 OS 缓冲：丢了只是少看最后一两条，UiDelta 会补。
        files.Calls.Clear();
        await store.AppendAsync(new MessageEntry
        {
            Id = "e003",
            Message = new UserMessage { Content = MessageContent.From("药老，在吗？"), Timestamp = 1764000000001L },
        }, CancellationToken.None);
        Assert.Contains("append", files.Calls);
        Assert.DoesNotContain("flush", files.Calls);

        // 别的 custom 类型也不 flush——否则"关键条目"就退化成了"所有 CustomEntry"。
        files.Calls.Clear();
        await store.AppendAsync(new CustomEntry { Id = "e004", CustomType = "yaolao.flags" }, CancellationToken.None);
        Assert.DoesNotContain("flush", files.Calls);
    }

    // ═══ T49 / T50（P5.5）：SessionFacts.AppendSync + store 写门 ═══

    [Fact]
    public async Task AppendSync_is_visible_in_the_index_before_the_file_exists()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, "World_w1/sessions/k.jsonl");
        var facts = SessionFacts.Create(store, "w1", "k", files);

        var first = facts.AppendSync(new ModelChangeEntry { Provider = "p", ModelId = "m1" });
        Assert.False(store.Exists);                                  // 懒创建：不建空文件
        Assert.Matches("^[0-9a-f]{8}$", first.Id);
        Assert.Null(first.ParentId);
        Assert.Contains(facts.Index.Path, e => e.Id == first.Id);

        var user = await facts.AppendAsync(
            new MessageEntry { Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 } },
            CancellationToken.None);
        Assert.True(store.Exists);

        var second = facts.AppendSync(new ThinkingLevelChangeEntry { ThinkingLevel = "high" });
        Assert.Equal(user.Id, second.ParentId);                      // parent = 当时的 leaf
        Assert.Equal(second.Id, facts.Index.LeafId);                 // leaf 推进
        await facts.FlushAsync(CancellationToken.None);

        var all = await store.ReadAllAsync(CancellationToken.None);
        Assert.Contains(all, e => e is ThinkingLevelChangeEntry t && t.ThinkingLevel == "high");
        Assert.Contains(all, e => e is ModelChangeEntry m && m.ModelId == "m1");
    }

    [Fact]
    public async Task AppendSync_and_AppendAsync_never_overlap_in_the_store()
    {
        var inner = new JsonlSessionStore(new MemoryFileStore(), "World_w1/sessions/k.jsonl");
        var tracking = new ConcurrencyTrackingStore(inner);
        var facts = SessionFacts.Create(tracking, "w1", "k", null);

        // 先建 header（首条对话），之后 AppendSync 走排队写路径
        await facts.AppendAsync(
            new MessageEntry { Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 } },
            CancellationToken.None);

        var appends = Task.Run(async () =>
        {
            for (var i = 0; i < 100; i++)
                await facts.AppendAsync(
                    new MessageEntry { Message = new UserMessage { Content = MessageContent.From("x" + i), Timestamp = i } },
                    CancellationToken.None);
        });
        var syncs = Task.Run(() =>
        {
            for (var i = 0; i < 100; i++)
                facts.AppendSync(new ThinkingLevelChangeEntry { ThinkingLevel = "high" });
        });

        await Task.WhenAll(appends, syncs);
        await facts.FlushAsync(CancellationToken.None);

        Assert.Equal(1, tracking.MaxConcurrency);                    // 同一时刻只有一个 store.AppendAsync 在跑
    }

    /// <summary>并发回归（P5.8 终审 Finding 1）：两个并发 <see cref="SessionFacts.AppendAsync"/> 必须整段串行化——
    /// 各自 Stamp 取父 + 落盘 + Append 推进 leaf 不能交错，否则先完成的那条会掉出当前分支（永久丢消息）。</summary>
    [Fact]
    public async Task Concurrent_AppendAsync_calls_are_serialized_and_both_messages_stay_on_the_branch()
    {
        var store = new BlockingFirstMessageStore();
        var facts = SessionFacts.Create(store, "w1", "k", null);

        var firstTask = facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("first"), Timestamp = 1 },
        }, CancellationToken.None);

        // 第一条已 Stamp 并卡在 store.AppendAsync（尚未 Append 进索引）：此刻第二个写者进来。
        await store.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        var secondTask = Task.Run(() => facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("second"), Timestamp = 2 },
        }, CancellationToken.None));

        // 修复后第二个写者在追加门上排队；修复前它会用同一个（空）leaf 盖章并立刻完成落盘。
        await Task.Delay(100);
        Assert.False(secondTask.IsCompleted);

        store.Release();
        var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(5));

        // 父链完整：second.ParentId == first.Id；两条都在当前分支（没有一条被挤出）。
        Assert.Equal(first.Id, second.ParentId);
        var path = facts.Index.Path;
        Assert.Equal(new[] { first.Id, second.Id }, path.Select(e => e.Id).ToArray());
        Assert.Equal(2, path.OfType<MessageEntry>().Count());

        // 落盘顺序与父链一致（父先写、子后写）。
        var persistedMessages = store.Entries.OfType<MessageEntry>().Select(e => e.Id).ToArray();
        Assert.Equal(new[] { first.Id, second.Id }, persistedMessages);
    }

    /// <summary>并发回归（Task 14 新模型）：<see cref="SessionFacts.AppendSync"/> <b>不再等</b>在飞的
    /// <see cref="SessionFacts.AppendAsync"/>——在飞条目在盖章时就已进索引、leaf 已推到它，所以同步条目直接接在它后面，
    /// 只入链就返回（不阻塞调用方）；落盘顺序仍与盖章顺序一致（盖章序 = 链序 = 磁盘序）。</summary>
    [Fact]
    public async Task AppendSync_does_not_wait_for_in_flight_AppendAsync_and_the_chain_stays_intact()
    {
        var store = new BlockingFirstMessageStore();
        var facts = SessionFacts.Create(store, "w1", "k", null);

        var firstTask = facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("first"), Timestamp = 1 },
        }, CancellationToken.None);
        await store.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        // 在飞条目（first）已盖章、已进索引：leaf 就是它。
        var inFlightId = facts.Index.LeafId;

        // 同步调用直接返回（旧模型在追加门上等这条在飞追加，会卡死到兜底超时而失败）。
        var syncTask = Task.Run(() => facts.AppendSync(new ThinkingLevelChangeEntry { ThinkingLevel = "high" }));
        var sync = await syncTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(inFlightId, sync.ParentId);   // 在飞条目已在索引里、leaf = first

        store.Release();
        var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(first.Id, sync.ParentId);

        var third = await facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("third"), Timestamp = 3 },
        }, CancellationToken.None);
        Assert.Equal(sync.Id, third.ParentId);

        var path = facts.Index.Path;
        Assert.Equal(new[] { first.Id, sync.Id, third.Id }, path.Select(e => e.Id).ToArray());

        await facts.FlushAsync(CancellationToken.None);
        var persisted = store.Entries
            .OfType<SessionEntry>()
            .Where(e => e is MessageEntry || e is ThinkingLevelChangeEntry)
            .Select(e => e.Id)
            .ToArray();
        Assert.Equal(new[] { first.Id, sync.Id, third.Id }, persisted);
    }

    /// <summary>阻塞型 store：第一条 <c>UserMessage("first")</c> 的 <see cref="ISessionStore.AppendAsync"/> 卡在闸门上，
    /// 其余写直接完成；记录所有落盘的 entry。</summary>
    private sealed class BlockingFirstMessageStore : ISessionStore
    {
        private readonly object _gate = new object();
        private readonly List<FileEntry> _entries = new List<FileEntry>();
        private readonly TaskCompletionSource<bool> _entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Entered => _entered.Task;

        internal IReadOnlyList<FileEntry> Entries
        {
            get { lock (_gate) return _entries.ToArray(); }
        }

        internal void Release() => _release.TrySetResult(true);

        public string? Location => "blocking-first.jsonl";

        public bool Exists => true;

        public async Task AppendAsync(FileEntry entry, CancellationToken ct)
        {
            if (entry is MessageEntry m && m.Message is UserMessage u
                && EntrySerializer.ExtractText(u.Content) == "first")
            {
                _entered.TrySetResult(true);
                await _release.Task.ConfigureAwait(false);
            }

            lock (_gate) _entries.Add(entry);
        }

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
        {
            lock (_gate) return Task.FromResult<IReadOnlyList<FileEntry>>(_entries.ToArray());
        }

        public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

        public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>并发探针：包一层真实 store，记录同一时刻有几个 <see cref="ISessionStore.AppendAsync"/> 在飞。</summary>
    /// <remarks>本文件的私有嵌套类。先记并发、再故意让出 1ms（放慢写以放大交错窗口），最后转发给内层。</remarks>
    private sealed class ConcurrencyTrackingStore : ISessionStore
    {
        private readonly ISessionStore _inner;
        private int _inFlight;
        private int _maxConcurrency;

        public ConcurrencyTrackingStore(ISessionStore inner) => _inner = inner;

        /// <summary>观测到的最大并发 <see cref="ISessionStore.AppendAsync"/> 数（写门生效时应为 1）。</summary>
        public int MaxConcurrency => Volatile.Read(ref _maxConcurrency);

        public string? Location => _inner.Location;

        public bool Exists => _inner.Exists;

        public async Task AppendAsync(FileEntry entry, CancellationToken ct)
        {
            var current = Interlocked.Increment(ref _inFlight);

            // 记录历史最大值：CAS 循环，避免两个线程同时把大值覆盖成小值。
            int observed;
            while (current > (observed = Volatile.Read(ref _maxConcurrency)))
            {
                if (Interlocked.CompareExchange(ref _maxConcurrency, current, observed) == observed) break;
            }

            try
            {
                await Task.Delay(1).ConfigureAwait(false);
                await _inner.AppendAsync(entry, ct).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct) => _inner.ReadAllAsync(ct);

        public Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);

        public Task DeleteAsync(CancellationToken ct) => _inner.DeleteAsync(ct);
    }

    /// <summary>记录调用序的 <see cref="IFileStore"/>：只记名字，行为转发给 <see cref="MemoryFileStore"/>。</summary>
    /// <remarks>本文件的私有嵌套类——别处的测试要用再提出来，现在只有一个消费者。</remarks>
    private sealed class RecordingFileStore : IFileStore
    {
        private readonly MemoryFileStore _inner = new MemoryFileStore();

        public List<string> Calls { get; } = new List<string>();

        /// <summary>某个方法被调了几次（<c>"append"</c> / <c>"exists"</c> / <c>"flush"</c> …）。</summary>
        public int CountOf(string method) => Calls.Count(c => string.Equals(c, method, StringComparison.Ordinal));

        public Task<bool> ExistsAsync(string relativePath, CancellationToken ct)
        {
            Calls.Add("exists");
            return _inner.ExistsAsync(relativePath, ct);
        }

        public Task<string?> ReadAllTextAsync(string relativePath, CancellationToken ct)
            => _inner.ReadAllTextAsync(relativePath, ct);

        public Task AppendLineAsync(string relativePath, string line, CancellationToken ct)
        {
            Calls.Add("append");
            return _inner.AppendLineAsync(relativePath, line, ct);
        }

        public Task WriteAllTextAsync(string relativePath, string content, CancellationToken ct)
        {
            Calls.Add("write");
            return _inner.WriteAllTextAsync(relativePath, content, ct);
        }

        public Task<IReadOnlyList<string>> ListFilesAsync(string relativeDir, string searchPattern, CancellationToken ct)
            => _inner.ListFilesAsync(relativeDir, searchPattern, ct);

        public Task DeleteAsync(string relativePath, CancellationToken ct)
            => _inner.DeleteAsync(relativePath, ct);

        public IAsyncEnumerable<string> ReadLinesAsync(string relativePath, CancellationToken ct)
            => _inner.ReadLinesAsync(relativePath, ct);

        public Task FlushAsync(string relativePath, CancellationToken ct)
        {
            Calls.Add("flush");
            return _inner.FlushAsync(relativePath, ct);
        }
    }
}
