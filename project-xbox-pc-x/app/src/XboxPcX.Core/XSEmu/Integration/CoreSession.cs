using System.Diagnostics;
using System.Text;
using XboxPcX.Core.Games;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.Core.XSEmu.Integration;

/// <summary>A running Core process, abstracted so the session logic can be tested without starting any program.</summary>
public interface ICoreProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
    int? ExitCode { get; }
    Task WaitForExitAsync(CancellationToken ct);
    void KillTree();
    event Action<string>? OutputLine;
}

public interface ICoreProcessLauncher
{
    ICoreProcess Start(string coreExe, IReadOnlyList<string> args, string workingDir);
}

/// <summary>Starts xsemu-core.exe with Process.Start. Used only after <see cref="CoreSession.CanStart"/> passes and the user confirms.</summary>
public sealed class SystemCoreProcessLauncher : ICoreProcessLauncher
{
    public ICoreProcess Start(string coreExe, IReadOnlyList<string> args, string workingDir)
    {
        var psi = new ProcessStartInfo(coreExe) { UseShellExecute = false, WorkingDirectory = workingDir, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = Process.Start(psi) ?? throw new InvalidOperationException("Windows did not start xsemu-core.exe.");
        return new Wrapped(p);
    }

    private sealed class Wrapped : ICoreProcess
    {
        private readonly Process _p;
        public event Action<string>? OutputLine;
        public Wrapped(Process p)
        {
            _p = p;
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) OutputLine?.Invoke(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) OutputLine?.Invoke("stderr: " + e.Data); };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
        }
        public int Id => _p.Id;
        public bool HasExited => _p.HasExited;
        public int? ExitCode => _p.HasExited ? _p.ExitCode : null;
        public Task WaitForExitAsync(CancellationToken ct) => _p.WaitForExitAsync(ct);
        public void KillTree() { try { _p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
        public void Dispose() => _p.Dispose();
    }
}

public enum CoreSessionMode { Run, InitDiagnostic }

public sealed class CoreSessionResult
{
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset EndedAt { get; set; }
    public CoreSessionMode Mode { get; init; }
    public string? GameFolder { get; init; }
    public HelloEvent? Hello { get; set; }
    public List<string> States { get; } = new();
    public ExitEvent? Exit { get; set; }
    public int? ProcessExitCode { get; set; }
    public bool PipeConnected { get; set; }
    public bool Crashed { get; set; }
    public string? Error { get; set; }
    public StatsEvent? LastStats { get; set; }
    public int StatsCount { get; set; }
    public List<string> SettingErrors { get; } = new();
    public string? LogPath { get; set; }

    /// <summary>Booted and reported a running state.</summary>
    public bool ReachedRunning => States.Contains("running");
    public bool Initialized => Hello is not null && PipeConnected;

    public string Summary =>
        Error is not null ? "Failed: " + Error
        : Crashed ? $"Crashed{(Exit?.Message is { } m ? ": " + m : ProcessExitCode is { } c ? $" (exit code {c}, no exit message)" : "")}"
        : Exit is not null ? $"Exited: {Exit.Reason}{(Exit.Message is { } msg ? " - " + msg : "")}"
        : "Ended";
}

/// <summary>
/// One run of the official Core through the launcher protocol (XSEmu docs/launcher-protocol.md). That document was
/// written for the removed legacy Core and states the new Core takes the protocol over; until a Core ships, this
/// adapter is unverified against a real Core. Interface used:
/// <c>xsemu-core.exe run --control-pipe &lt;name&gt; [--settings &lt;file&gt;] &lt;game folder&gt;</c>.
/// Every event is logged to logs/core-sessions. No exit line before the process ends = crash (protocol doc).
/// </summary>
public sealed class CoreSession : IAsyncDisposable
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(5);

    private readonly ICoreProcessLauncher _launcher;
    private readonly string _logDir;
    private ControlPipeServer? _pipe;
    private ICoreProcess? _process;
    private StreamWriter? _log;
    private readonly object _logLock = new();

    public CoreSessionResult? Result { get; private set; }
    public bool IsRunning => _process is { HasExited: false };
    public event Action<CoreEvent>? EventReceived;

    public CoreSession(ICoreProcessLauncher launcher, string logDir)
    {
        _launcher = launcher;
        _logDir = logDir;
    }

    /// <summary>All gates for starting the Core. The UI must also get an explicit confirmation.</summary>
    public static LaunchDecision CanStart(CoreReadinessReport readiness, XsemuInstall? install, HardwareProfile? profile, GameEntry? game)
    {
        if (readiness.Status != CoreStatus.Ready) return new(false, $"{readiness.Status.Label()}: {readiness.Headline}. The Core runs only when it is CORE READY.");
        if (install is null || readiness.CoreInstall is null || install.Folder != readiness.CoreInstall.Folder) return new(false, "The verified Core install wasn't found.");
        var open = LaunchGuard.CanOpenLauncher(install);
        if (!open.Allowed) return open;
        if (game is not null)
        {
            var g = LaunchGuard.CanLaunchGame(game, install, profile);
            if (!g.Allowed) return g;
        }
        else return new(false, "Choose a game from the library: the Core's run command needs a game folder.");
        return new(true, $"Starts xsemu-core.exe run for {game.Name}.");
    }

    public static IReadOnlyList<string> BuildRunArgs(string pipeName, string? settingsFile, string gameFolder)
    {
        var args = new List<string> { "run", "--control-pipe", pipeName };
        if (settingsFile is not null) { args.Add("--settings"); args.Add(settingsFile); }
        args.Add(gameFolder);
        return args;
    }

    /// <param name="gameFolder">The unpacked game folder. "run" always takes one (the protocol documents no game-less mode),
    /// so an initialization diagnostic also needs one; it stops the Core as soon as it says hello.</param>
    public async Task<CoreSessionResult> RunAsync(XsemuInstall install, string gameFolder, string? settingsFile, CoreSessionMode mode, CancellationToken ct)
    {
        if (install.CoreExe is null) throw new InvalidOperationException("No xsemu-core.exe in this install.");
        if (string.IsNullOrWhiteSpace(gameFolder) || !Directory.Exists(gameFolder)) throw new InvalidOperationException("Choose an unpacked game folder: the Core's run command needs one.");
        var result = Result = new CoreSessionResult { StartedAt = DateTimeOffset.Now, Mode = mode, GameFolder = gameFolder };
        Directory.CreateDirectory(_logDir);
        result.LogPath = Path.Combine(_logDir, $"core-{result.StartedAt:yyyyMMdd-HHmmss}-{mode}.log");
        // FileShare.ReadWrite: log viewers that open with write sharing can follow it while the Core runs.
        _log = new StreamWriter(new FileStream(result.LogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        WriteLog($"PROJECT XBOX PC X Core session; install {install.Label}; mode {mode}; game {gameFolder ?? "(none)"}");

        _pipe = new ControlPipeServer();
        var helloSeen = new TaskCompletionSource<HelloEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pipe.EventReceived += e =>
        {
            WriteLog("ev  " + e.Raw);
            switch (e)
            {
                case HelloEvent h: result.Hello = h; helloSeen.TrySetResult(h); break;
                case StateEvent s: result.States.Add(s.State); break;
                case StatsEvent st: result.LastStats = st; result.StatsCount++; break;
                case ExitEvent x: result.Exit = x; break;
                case SettingErrorEvent se: result.SettingErrors.Add($"{se.Id}: {se.Message}"); break;
            }
            EventReceived?.Invoke(e);
        };

        var args = BuildRunArgs(_pipe.Name, settingsFile, gameFolder);
        WriteLog("cmd xsemu-core.exe " + string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
        LaunchGuard.ApplyGpuPreference(install);
        try
        {
            _process = _launcher.Start(install.CoreExe, args, install.Folder);
            _process.OutputLine += l => WriteLog("out " + l);
            var connect = _pipe.WaitForCoreAsync(ConnectTimeout, ct);
            var exited = _process.WaitForExitAsync(ct);
            _ = connect.ContinueWith(c => _ = c.Exception, TaskContinuationOptions.OnlyOnFaulted); // observed even if the Core exits first
            if (await Task.WhenAny(connect, exited).ConfigureAwait(false) == connect)
            {
                await connect.ConfigureAwait(false);
                result.PipeConnected = true;
                if (mode == CoreSessionMode.InitDiagnostic)
                {
                    var hello = await Task.WhenAny(helloSeen.Task, exited, Task.Delay(ConnectTimeout, ct)).ConfigureAwait(false);
                    if (hello == helloSeen.Task) await StopAsync().ConfigureAwait(false);
                    else if (!_process.HasExited) { result.Error = "Connected but sent no hello."; await StopAsync().ConfigureAwait(false); }
                }
            }
            await exited.ConfigureAwait(false);
            result.ProcessExitCode = _process.ExitCode;
            if (!result.PipeConnected)
            {
                // A Core that connects, writes and exits quickly can finish before the connection is seen here.
                // Give the accept a moment to complete so its lines are still read; a Core that never connected times out quietly.
                if (await Task.WhenAny(connect, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None)).ConfigureAwait(false) == connect
                    && connect.IsCompletedSuccessfully)
                    result.PipeConnected = true;
            }
        }
        catch (TimeoutException ex) { result.Error = ex.Message; _process?.KillTree(); }
        catch (OperationCanceledException) { result.Error = "Cancelled."; await StopAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        { result.Error = ex.Message; _process?.KillTree(); }
        finally
        {
            // Read every line the Core wrote before it exited (exit, final stats) before judging the session.
            if (_pipe is not null && !await _pipe.DrainAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
                WriteLog("warn control pipe still open 2 s after the Core exited; later lines are not counted");
            result.EndedAt = DateTimeOffset.Now;
            result.Crashed = result.Error is null && (result.Exit is null || result.Exit.IsFailure)
                             && !(mode == CoreSessionMode.InitDiagnostic && result.Hello is not null && result.Exit is null && _stopRequested);
            WriteLog($"end {result.Summary}; process exit code {result.ProcessExitCode?.ToString() ?? "?"}");
            // The session is over: close the log so it can be read (Windows refuses File.ReadAllText while a writer holds it).
            lock (_logLock) { _log?.Dispose(); _log = null; }
            Log.Write(result.Crashed || result.Error is not null ? LogLevel.Warning : LogLevel.Info, "Core", $"Session ({mode}): {result.Summary}");
        }
        return result;
    }

    private bool _stopRequested;

    /// <summary>Asks the Core to stop, then kills the process tree after 5 s (the launcher's documented behaviour).</summary>
    public async Task StopAsync()
    {
        _stopRequested = true;
        if (_process is null || _process.HasExited) return;
        if (_pipe is not null) await _pipe.SendAsync(CoreProtocol.Stop()).ConfigureAwait(false);
        WriteLog("cmd stop");
        try { await _process.WaitForExitAsync(new CancellationTokenSource(StopGrace).Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { WriteLog("stop timed out; killing the process tree"); _process.KillTree(); }
    }

    public Task<bool> SendAsync(string line) { WriteLog("cmd " + line); return _pipe?.SendAsync(line) ?? Task.FromResult(false); }

    private void WriteLog(string line)
    {
        lock (_logLock) { try { _log?.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} {line}"); } catch (ObjectDisposedException) { } }
    }

    public async ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false }) _process.KillTree();
        _process?.Dispose();
        if (_pipe is not null) await _pipe.DisposeAsync().ConfigureAwait(false);
        lock (_logLock) { _log?.Dispose(); _log = null; }
    }
}
