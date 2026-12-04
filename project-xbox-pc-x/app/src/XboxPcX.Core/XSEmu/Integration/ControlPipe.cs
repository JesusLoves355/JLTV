using System.IO.Pipes;
using System.Text;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.Core.XSEmu.Integration;

/// <summary>
/// The launcher end of the control pipe (docs/launcher-protocol.md: the launcher creates \\.\pipe\&lt;name&gt; and the
/// Core connects to it with --control-pipe &lt;name&gt;). One client; UTF-8 JSON lines both ways.
/// </summary>
public sealed class ControlPipeServer : IAsyncDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private StreamWriter? _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task? _reader;

    public string Name { get; }
    public bool Connected => _pipe.IsConnected;
    public event Action<CoreEvent>? EventReceived;
    public event Action? Disconnected;

    public ControlPipeServer(string? name = null)
    {
        Name = name ?? "pxpcx-" + Guid.NewGuid().ToString("N")[..12];
        _pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    public async Task WaitForCoreAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        linked.CancelAfter(timeout);
        try { await _pipe.WaitForConnectionAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"The Core didn't connect to the control pipe within {timeout.TotalSeconds:0} s."); }
        _writer = new StreamWriter(_pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        _reader = Task.Run(ReadLoop);
    }

    private async Task ReadLoop()
    {
        try
        {
            using var reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            while (!_cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;
                if (line.Length > CoreProtocol.MaxLineBytes) { Log.Warn("Core", "Dropped an oversized control-pipe line."); continue; }
                EventReceived?.Invoke(CoreProtocol.Parse(line));
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException ex) { Log.Debug("Core", "Control pipe closed: " + ex.Message); }
        catch (ObjectDisposedException) { }
        Disconnected?.Invoke();
    }

    /// <summary>
    /// After the Core process has exited, waits until every line it wrote has been read (the pipe reports end of stream),
    /// up to <paramref name="timeout"/>. Returns false if the reader was still busy when time ran out.
    /// </summary>
    public async Task<bool> DrainAsync(TimeSpan timeout)
    {
        if (_reader is null) return true;
        try { await _reader.WaitAsync(timeout).ConfigureAwait(false); return true; }
        catch (TimeoutException) { return false; }
    }

    public async Task<bool> SendAsync(string jsonLine)
    {
        if (_writer is null || !_pipe.IsConnected) return false;
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try { await _writer.WriteLineAsync(jsonLine).ConfigureAwait(false); return true; }
        catch (IOException) { return false; }
        finally { _writeLock.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { if (_reader is not null) await _reader.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        await _pipe.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
