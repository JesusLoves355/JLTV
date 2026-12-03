using XboxPcX.Core.Hardware;

namespace XboxPcX.Core.XSEmu.Integration;

public enum ModuleState
{
    /// <summary>Implemented and usable today.</summary>
    WorksNow,
    /// <summary>Implemented against XSEmu's documented interface; needs a released Core before it can do anything.</summary>
    WaitsForCore,
    /// <summary>XSEmu documents nothing for this yet; a clearly marked placeholder that does nothing.</summary>
    Placeholder,
}

public sealed record IntegrationModule(string Name, string Stage, ModuleState State, string ImplementedBy, string Interface, string Detail);

/// <summary>
/// The modular integration with the official Core, stage by stage, and what each stage depends on. This is the honest
/// map shown on the Core Readiness page: what already works, what waits for a Core, and what is only a placeholder.
/// </summary>
public static class IntegrationModules
{
    public static IReadOnlyList<IntegrationModule> Describe(CoreStatus status)
    {
        var ready = status == CoreStatus.Ready;
        ModuleState Core() => ready ? ModuleState.WorksNow : ModuleState.WaitsForCore;
        return new IntegrationModule[]
        {
            new("Core discovery", "1", ModuleState.WorksNow, "ReleaseClassifier, RemoteZipLister",
                "GitHub releases API; release zip file list", "Reads each official release and lists its zip's files (HTTP Range, no download) to see whether xsemu-core.exe is inside. A manifest \"core\" entry is ignored, as XSEmu's own launcher does."),
            new("Installation", "2", ModuleState.WorksNow, "DownloadManager, XsemuInstallManager",
                "GitHub SHA-256 digests", "Downloads only after you approve, checks size and SHA-256, unpacks only after you confirm, and records the hash of every program file."),
            new("Version management", "3", ModuleState.WorksNow, "SemVersion, InstallHistory",
                "Release tags", "Orders versions the way XSEmu does (0.1.1-pre.1 > 0.1.0) and keeps an install history."),
            new("Configuration", "4", Core(), "CoreConfiguration",
                "core-settings.toml (launcher-protocol.md)", "Reads and writes the Core's flat settings file. Setting names come from the Core's own \"settings\" message, so there is nothing to configure until a Core runs."),
            new("Dependency checks", "5", ModuleState.WorksNow, "CoreDependencyChecker",
                "ARCHITECTURE.md requirements", "Windows x64, build 26100+, SM 6.6 + mesh shaders, d3d12/GameInput/XAudio2 DLLs, 16 GB RAM, commit headroom, disk space."),
            new("Initialization", "6", Core(), "CoreSession (InitDiagnostic)",
                "run --control-pipe; hello / exit messages", "Starts the Core on a game folder you choose, waits for its hello, then stops it. Runs only on request, after confirmation, when the Core is CORE READY."),
            new("Game loading", "7", Core(), "CoreSession",
                "run <game folder>; state booting → running", "Hands the unpacked game folder to the Core. Encrypted packages are never passed."),
            new("Game execution", "8", Core(), "CoreSession, ControlPipeServer",
                "pause / resume / stop / overlay / focus", "Controls the running game over the control pipe. Stop asks first and ends the process tree after 5 s."),
            new("Input", "9", Core(), "CoreInputAdapter",
                "GameInput (ARCHITECTURE.md); setting input.gameinput", "The Core reads controllers itself through GameInput. The app checks GameInput.dll and stops its own controller navigation while a game has focus."),
            new("Audio", "10", Core(), "CoreAudioAdapter",
                "XAudio2 at 48 kHz (ARCHITECTURE.md)", "The Core plays sound through XAudio2 on the default device. The app checks that a device exists and supports 48 kHz before a launch."),
            new("Error reporting", "11", ModuleState.WorksNow, "CoreSession logs, InstallHistory",
                "exit {reason, message}; no exit line = crash", "Every Core session gets a log in logs/core-sessions; failures are recorded."),
            new("Compatibility reporting", "12", ModuleState.WorksNow, "LabStore",
                "GTA VI Compatibility Lab", "Results of real runs go into the Lab with date, versions, hardware and evidence."),
            new("Performance data", "13", Core(), "StatsEvent",
                "stats {fps, frame_ms, ...}", "Shows only what the Core measures and sends. Nothing is estimated."),
            new("Game-package inspection", "14", ModuleState.Placeholder, "(placeholder)",
                "xsemu-core inspect: no output format documented", "Inspect output isn't documented, so it is shown as text only and never parsed into results."),
        };
    }
}

/// <summary>
/// Input side of the Core. Per ARCHITECTURE.md the Core reads devices itself through GameInput, with the setting
/// <c>input.gameinput</c> = <c>host</c> (default) or <c>core</c>. The app doesn't feed input into the Core; it checks
/// GameInput is present and keeps its own controller navigation out of the way while a game runs.
/// </summary>
public static class CoreInputAdapter
{
    public const string GameInputDll = "GameInput.dll";

    public static DependencyResult CheckGameInput(string system32, Func<string, bool> exists) =>
        exists(Path.Combine(system32, GameInputDll))
            ? new("GameInput", true, CheckState.Pass, "GameInput.dll is in System32; the Core can read controllers.")
            : new("GameInput", true, CheckState.Fail, "GameInput.dll is missing: the Core won't see controllers.", "Install Gaming Services / the Xbox app.", "ms-windows-store://pdp/?productid=9MWPM2CQNLHN");

    /// <summary>The app's controller navigation must not react while the Core has the game in focus.</summary>
    public static bool AppNavigationAllowed(bool coreRunning, bool gameFocused) => !(coreRunning && gameFocused);
}

/// <summary>Audio side of the Core: XAudio2 at 48 kHz on the default output (ARCHITECTURE.md).</summary>
public static class CoreAudioAdapter
{
    public const int CoreSampleRate = 48000;

    public static DependencyResult Check(bool hasDefaultOutput, bool? supports48k, string? deviceName) =>
        !hasDefaultOutput ? new("Audio output", true, CheckState.Fail, "No default audio output device. The Core plays sound on the default device.", "Connect or enable an output in Settings > Sound.", "ms-settings:sound")
        : supports48k == false ? new("Audio output", true, CheckState.Partial, $"{deviceName}: 48 kHz isn't supported in shared mode; Windows will resample.")
        : new("Audio output", true, supports48k == true ? CheckState.Pass : CheckState.Unknown, $"{deviceName ?? "Default device"}{(supports48k == true ? ": 48 kHz supported" : "")}");
}
