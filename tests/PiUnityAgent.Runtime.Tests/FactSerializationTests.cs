using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>文件行的形状：12 个判别串逐字对 + <see cref="FileEntry"/> 零字段。T1 / T3（spec §9.2）。</summary>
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
}
