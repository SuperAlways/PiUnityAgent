using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Api;
using Xunit;

namespace PiUnityAgent.Ai.Tests.Api;

public class SseEventReaderTests
{
    [Fact]
    public async Task SseReader_Parses_Event_Data_And_Multiline()
    {
        var bytes = Encoding.UTF8.GetBytes(
            "event: response.output_text.delta\n" +
            "data: {\"delta\":\"a\"}\n" +
            "data: {\"delta\":\"b\"}\n\n" +
            "data: [DONE]\n\n");
        await using var stream = new MemoryStream(bytes);

        var events = new List<SseEvent>();
        await foreach (var evt in SseEventReader.ReadAsync(stream, CancellationToken.None))
        {
            events.Add(evt);
        }

        Assert.Equal("response.output_text.delta", events[0].Event);
        Assert.Equal("{\"delta\":\"a\"}\n{\"delta\":\"b\"}", events[0].Data);
        Assert.Equal("[DONE]", events[1].Data);
    }

    [Fact]
    public async Task SseReader_Skips_Comments_And_Captures_Id()
    {
        var bytes = Encoding.UTF8.GetBytes(
            ": keep-alive\n" +
            "id: 42\n" +
            "event: ping\n" +
            "data: x\n\n");
        await using var stream = new MemoryStream(bytes);

        var events = await ReadAll(stream);

        var evt = Assert.Single(events);
        Assert.Equal("ping", evt.Event);
        Assert.Equal("x", evt.Data);
        Assert.Equal("42", evt.Id);
    }

    [Fact]
    public async Task SseReader_Drops_Event_Without_Data()
    {
        var bytes = Encoding.UTF8.GetBytes("event: foo\n\ndata: real\n\n");
        await using var stream = new MemoryStream(bytes);

        var events = await ReadAll(stream);

        var evt = Assert.Single(events);
        Assert.Equal("real", evt.Data);
    }

    [Fact]
    public async Task SseReader_Handles_Field_Without_Colon_And_No_Space()
    {
        var bytes = Encoding.UTF8.GetBytes("data\n\n");
        await using var stream = new MemoryStream(bytes);

        var events = await ReadAll(stream);

        var evt = Assert.Single(events);
        Assert.Equal("", evt.Data);
    }

    [Fact]
    public async Task SseReader_Handles_CrLf_Line_Endings()
    {
        var bytes = Encoding.UTF8.GetBytes("data: a\r\ndata: b\r\n\r\n");
        await using var stream = new MemoryStream(bytes);

        var events = await ReadAll(stream);

        var evt = Assert.Single(events);
        Assert.Equal("a\nb", evt.Data);
    }

    [Fact]
    public async Task SseReader_Resets_Event_After_Dispatch()
    {
        var bytes = Encoding.UTF8.GetBytes(
            "event: first\ndata: 1\n\n" +
            "data: 2\n\n");
        await using var stream = new MemoryStream(bytes);

        var events = await ReadAll(stream);

        Assert.Equal(2, events.Count);
        Assert.Equal("first", events[0].Event);
        Assert.Null(events[1].Event);
    }

    [Fact]
    public async Task SseReader_Empty_Stream_Yields_Nothing()
    {
        await using var stream = new MemoryStream(Array.Empty<byte>());

        var events = await ReadAll(stream);

        Assert.Empty(events);
    }

    [Fact]
    public async Task SseReader_Decodes_Utf8()
    {
        var bytes = Encoding.UTF8.GetBytes("data: {\"city\":\"杭州\"}\n\n");
        await using var stream = new MemoryStream(bytes);

        var events = await ReadAll(stream);

        Assert.Equal("{\"city\":\"杭州\"}", Assert.Single(events).Data);
    }

    [Fact]
    public async Task SseReader_Lets_Read_Exceptions_Propagate()
    {
        await using var stream = new ThrowingStream();

        await Assert.ThrowsAsync<IOException>(async () =>
        {
            await foreach (var _ in SseEventReader.ReadAsync(stream, CancellationToken.None))
            {
            }
        });
    }

    [Fact]
    public async Task SseReader_Honors_Cancellation_Between_Awaits()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("data: a\n\ndata: b\n\n"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in SseEventReader.ReadAsync(stream, cts.Token))
            {
            }
        });
    }

    // ---- 回归锁定（对齐上游 packages/ai/src/utils/sse.ts 的 SseDecoder 语义）----

    [Fact]
    public async Task Sse_Splits_Lf_Crlf_And_Cr_Line_Endings()
    {
        const string lf = "event: lf\ndata: one\n\n";
        const string crlf = "event: crlf\r\ndata: two\r\n\r\n";
        const string cr = "event: cr\rdata: three\r\r"; // CR-only：\r 后面不跟 \n
        Assert.DoesNotContain('\n', cr);

        var bytes = Encoding.UTF8.GetBytes(lf + crlf + cr);
        await using var stream = new MemoryStream(bytes);

        var events = await ReadAll(stream);

        Assert.Equal(3, events.Count);
        Assert.Equal(("lf", "one"), (events[0].Event, events[0].Data));
        Assert.Equal(("crlf", "two"), (events[1].Event, events[1].Data));
        Assert.Equal(("cr", "three"), (events[2].Event, events[2].Data));
    }

    [Fact]
    public async Task Sse_Incomplete_Line_Across_Chunks_Yields_One_Event()
    {
        await using var stream = new ChunkedStream();

        // 每个 Push 独占一次 ReadAsync 的返回，因此下面的切分点必然落在两次读取之间。
        stream.Push("event: message_start\ndata: {\"a\":1");
        stream.Push(",\"b\":2}\n\n");
        stream.Complete();

        var events = await ReadAll(stream);

        var evt = Assert.Single(events);
        Assert.Equal("message_start", evt.Event);
        Assert.Equal("{\"a\":1,\"b\":2}", evt.Data);
    }

    [Fact]
    public async Task Sse_CrLf_Split_Across_Chunk_And_Buffer_Boundary_Is_One_Terminator()
    {
        // 切分点落在 CR 与 LF 之间：若把 \r\n 当成两个终止符，就会多出一个空行把事件劈成两条。
        await using (var chunked = new ChunkedStream())
        {
            chunked.Push("event: e\ndata: first\r");
            chunked.Push("\ndata: second\n\n");
            chunked.Complete();

            var evt = Assert.Single(await ReadAll(chunked));
            Assert.Equal("e", evt.Event);
            Assert.Equal("first\nsecond", evt.Data);
        }

        // StreamReader 内部 1024 字符缓冲的边界：让 "\r" 恰好落在第 1024 个字符上（大事件的真实场景）。
        var pad = new string('a', 1017); // "data: " 占 6 字符 → 行内容 1023 字符，"\r" 落在索引 1023
        var bytes = Encoding.UTF8.GetBytes("data: " + pad + "\r\ndata: tail\n\n");
        await using var buffered = new MemoryStream(bytes);

        var evt2 = Assert.Single(await ReadAll(buffered));
        Assert.Equal(pad + "\ntail", evt2.Data);
    }

    [Fact]
    public async Task Sse_Blank_Line_Ends_An_Event()
    {
        // 空行是分隔符：两条 data 之间若没有空行才会被 \n 连成一条。
        var bytes = Encoding.UTF8.GetBytes("data: first\n\ndata: second\n\n");
        await using var stream = new MemoryStream(bytes);

        var events = await ReadAll(stream);

        Assert.Equal(2, events.Count);
        Assert.Equal("first", events[0].Data);
        Assert.Equal("second", events[1].Data);
    }

    [Fact]
    public async Task Sse_Multi_Data_Lines_Are_Joined_With_Newline()
    {
        var bytes = Encoding.UTF8.GetBytes("data: a\ndata: b\ndata: c\n\n");
        await using var stream = new MemoryStream(bytes);

        var events = await ReadAll(stream);

        var evt = Assert.Single(events);
        Assert.Equal(string.Join("\n", new[] { "a", "b", "c" }), evt.Data);
        Assert.Equal(2, evt.Data.Count(c => c == '\n'));
        Assert.DoesNotContain('\r', evt.Data);
    }

    private static async Task<List<SseEvent>> ReadAll(Stream stream)
    {
        var events = new List<SseEvent>();
        await foreach (var evt in SseEventReader.ReadAsync(stream, CancellationToken.None))
        {
            events.Add(evt);
        }

        return events;
    }

    /// <summary>
    /// 按块供字节的只读流：每次 <see cref="ReadAsync(byte[], int, int, CancellationToken)"/> 只返回一个块，
    /// 用于把切分点固定在两次读取之间（<see cref="MemoryStream"/> 做不到这一点）。
    /// 队列空且未完成时等待而不返回 0——返回 0 会被 <see cref="StreamReader"/> 当成流结束。
    /// </summary>
    private sealed class ChunkedStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private byte[] _current = Array.Empty<byte>();
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void Push(string text) => _chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public void Complete() => _chunks.Writer.TryComplete();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            while (true)
            {
                if (_offset < _current.Length)
                {
                    var n = Math.Min(count, _current.Length - _offset);
                    Array.Copy(_current, _offset, buffer, offset, n);
                    _offset += n;
                    return n;
                }

                if (_chunks.Reader.TryRead(out var next))
                {
                    _current = next;
                    _offset = 0;
                    continue;
                }

                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
            }
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("boom");

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromException<int>(new IOException("boom"));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

