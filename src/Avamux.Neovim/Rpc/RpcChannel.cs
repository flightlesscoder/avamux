using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Avamux.Neovim.Redraw;
using MessagePack;

namespace Avamux.Neovim.Rpc;

/// <summary>An error nvim returned for a request.</summary>
public sealed class NvimException(string message) : Exception(message);

/// <summary>
/// msgpack-rpc over nvim's stdin and stdout (FVim's neovim.fs, without its remote modes). A background thread reads
/// messages: responses complete their pending calls, "redraw" notifications are parsed into events, other
/// notifications and nvim's own requests go to handlers. Writes are queued and sent by one writer task, so callers on
/// the UI thread never wait for the pipe.
/// </summary>
public sealed class RpcChannel : IAsyncDisposable
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<object?>> _pending = new();
    private readonly Channel<byte[]> _writes = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private long _nextId;
    private Task? _writer;
    private int _closed;

    /// <summary>Raised on the reader thread for each redraw notification, with its events in order.</summary>
    public Action<List<RedrawEvent>>? Redraw { get; set; }
    /// <summary>Raised on the reader thread for other notifications.</summary>
    public Action<string, object?[]>? Notification { get; set; }
    /// <summary>Answers nvim's own requests (rpcrequest): return the result, or throw for an error.</summary>
    public Func<string, object?[], Task<object?>>? Request { get; set; }
    /// <summary>Raised once when the stream ends: null on a plain end, else what went wrong.</summary>
    public event Action<RpcClosed>? Closed;

    public RpcChannel(Stream fromNvim, Stream toNvim)
    {
        _input = fromNvim;
        _output = toNvim;
    }

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public void Start()
    {
        _writer = Task.Run(WriteLoop);
        new Thread(ReadLoop) { IsBackground = true, Name = "nvim rpc reader" }.Start();
    }

    /// <summary>Calls an API function and waits for its result. Throws <see cref="NvimException"/> with nvim's message on an error.</summary>
    public Task<object?> CallAsync(string method, params object?[] args)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (IsClosed) { tcs.SetException(new NvimException("Neovim is not running.")); return tcs.Task; }
        _pending[id] = tcs;
        Send((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(4);
            w.Write(0);
            w.Write(id);
            w.Write(method);
            WriteArgs(ref w, args);
        });
        return tcs.Task;
    }

    /// <summary>Sends a notification: nvim runs it but does not answer (input, resize).</summary>
    public void Notify(string method, params object?[] args)
    {
        if (IsClosed) return;
        Send((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(3);
            w.Write(2);
            w.Write(method);
            WriteArgs(ref w, args);
        });
    }

    private delegate void WriteAction(ref MessagePackWriter w);

    private void Send(WriteAction write)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        var w = new MessagePackWriter(buf);
        write(ref w);
        w.Flush();
        _writes.Writer.TryWrite(buf.WrittenSpan.ToArray());
    }

    private static void WriteArgs(ref MessagePackWriter w, object?[] args)
    {
        w.WriteArrayHeader(args.Length);
        foreach (var a in args) MsgPack.Write(ref w, a);
    }

    private async Task WriteLoop()
    {
        try
        {
            var reader = _writes.Reader;
            while (await reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (reader.TryRead(out var bytes)) await _output.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                await _output.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    private void ReadLoop()
    {
        RpcClosed result = RpcClosed.Ended;
        try
        {
            // The first bytes must be msgpack (an array of 3 or 4): anything else is a wrapper or config printing to stdout,
            // which breaks the protocol. Show what came instead.
            var first = new byte[8192];
            var got = _input.Read(first, 0, first.Length);
            if (got <= 0) { result = RpcClosed.Ended; return; }
            if (first[0] is not (0x93 or 0x94))
            {
                var text = new StringBuilder(Encoding.UTF8.GetString(first, 0, got));
                var until = DateTime.UtcNow.AddMilliseconds(300);
                var more = new byte[4096];
                while (text.Length < 4000 && DateTime.UtcNow < until)
                {
                    var t = _input.ReadAsync(more, 0, more.Length);
                    if (!t.Wait(until - DateTime.UtcNow) || t.Result <= 0) break;
                    text.Append(Encoding.UTF8.GetString(more, 0, t.Result));
                }
                result = new RpcClosed(RpcCloseKind.CorruptOutput, text.ToString());
                return;
            }
            using var reader = new MessagePackStreamReader(new PrefixStream(first, got, _input), leaveOpen: true);
            var events = new List<RedrawEvent>(256);
            while (!_cts.IsCancellationRequested)
            {
                var next = reader.ReadAsync(_cts.Token).AsTask().GetAwaiter().GetResult();
                if (next is not { } msg) break;
                Dispatch(msg, events);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        catch (Exception e) { result = new RpcClosed(RpcCloseKind.Error, e.ToString()); }
        finally { Close(result); }
    }

    private void Dispatch(ReadOnlySequence<byte> msg, List<RedrawEvent> events)
    {
        var r = new MessagePackReader(msg);
        var n = r.ReadArrayHeader();
        var type = r.ReadInt32();
        switch (type)
        {
            case 1 when n == 4:
            {
                var id = r.ReadInt64();
                var err = MsgPack.Read(ref r);
                var res = MsgPack.Read(ref r);
                if (_pending.TryRemove(id, out var tcs))
                {
                    if (err is not null) tcs.TrySetException(new NvimException(MsgPack.Describe(err)));
                    else tcs.TrySetResult(res);
                }
                break;
            }
            case 2 when n == 3:
            {
                var method = r.ReadString() ?? "";
                if (method == "redraw")
                {
                    events.Clear();
                    Parser.ParseRedraw(ref r, events);
                    Redraw?.Invoke(events);
                }
                else Notification?.Invoke(method, MsgPack.Read(ref r) as object?[] ?? []);
                break;
            }
            case 0 when n == 4:
            {
                var id = r.ReadInt64();
                var method = r.ReadString() ?? "";
                var args = MsgPack.Read(ref r) as object?[] ?? [];
                _ = AnswerAsync(id, method, args);
                break;
            }
        }
    }

    private async Task AnswerAsync(long id, string method, object?[] args)
    {
        object? result = null, error = null;
        try
        {
            if (Request is null) error = $"avim has no handler for '{method}'.";
            else result = await Request(method, args).ConfigureAwait(false);
        }
        catch (Exception e) { error = e.Message; }
        Send((ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(4);
            w.Write(1);
            w.Write(id);
            MsgPack.Write(ref w, error);
            MsgPack.Write(ref w, result);
        });
    }

    private void Close(RpcClosed why)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        foreach (var (_, tcs) in _pending) tcs.TrySetException(new NvimException("Neovim has exited."));
        _pending.Clear();
        _writes.Writer.TryComplete();
        Closed?.Invoke(why);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _writes.Writer.TryComplete();
        try { _input.Dispose(); } catch { }
        try { _output.Dispose(); } catch { }
        if (_writer is not null) await Task.WhenAny(_writer, Task.Delay(500)).ConfigureAwait(false);
        Close(RpcClosed.Ended);
    }

    /// <summary>A stream that gives some bytes already read, then the rest of another stream.</summary>
    private sealed class PrefixStream(byte[] prefix, int length, Stream rest) : Stream
    {
        private int _pos;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_pos < length)
            {
                var n = Math.Min(buffer.Length, length - _pos);
                prefix.AsSpan(_pos, n).CopyTo(buffer);
                _pos += n;
                return n;
            }
            return rest.Read(buffer);
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos < length) return Read(buffer.Span);
            return await rest.ReadAsync(buffer, ct).ConfigureAwait(false);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

public enum RpcCloseKind { Ended, CorruptOutput, Error }

/// <summary>Why the channel closed: it ended, nvim's stdout was not msgpack (<see cref="Detail"/> holds what came), or an error.</summary>
public sealed record RpcClosed(RpcCloseKind Kind, string Detail)
{
    public static readonly RpcClosed Ended = new(RpcCloseKind.Ended, "");
}
