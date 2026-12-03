using System.Diagnostics;
using XboxPcX.Core.Games;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.Core.XSEmu;

public sealed record LaunchDecision(bool Allowed, string Reason);

/// <summary>
/// The only place that starts programs. Every launch needs: a PROJECT XBOX PC X install record, an unchanged hash for
/// every recorded executable, and an explicit user confirmation in the UI. Third-party runners are never started.
/// </summary>
public static class LaunchGuard
{
    public static LaunchDecision CanOpenLauncher(XsemuInstall? install)
    {
        if (install is null) return new(false, "No XSEmu install. Download and install a verified release first (Downloads).");
        if (!install.Verified) return new(false, "This XSEmu folder wasn't installed from a checksum-verified release, so it won't be started.");
        if (install.LauncherExe is null) return new(false, "XSEmuLauncher.exe is missing from the install.");
        if (!OperatingSystem.IsWindows()) return new(false, "XSEmu runs on Windows only.");
        var integrity = XsemuInstallManager.VerifyIntegrity(install);
        if (!integrity.Ok) return new(false, "Integrity check failed: " + string.Join("; ", integrity.Problems.Take(4)));
        return new(true, "Verified install; executables unchanged since install.");
    }

    public static LaunchDecision CanLaunchGame(GameEntry game, XsemuInstall? install)
    {
        if (game.Status != InstallStatus.Installed) return new(false, $"{game.Name}: {game.StatusText}. {game.StatusDetail}");
        var open = CanOpenLauncher(install);
        if (!open.Allowed) return open;
        if (!install!.HasCore)
            return new(false, "The installed XSEmu release has no XSEmu Core (v0.4.0 removed it; the new Core isn't released). Games can only be launched with the official Core. Third-party runners are not offered.");
        return new(true, "Opens the verified XSEmu launcher. Pick XSEmu Core, not a runner, under \"Runs with\".");
    }

    public static LaunchDecision CanInspect(GameEntry game, XsemuInstall? install)
    {
        if (game.Folder is null || game.Status is InstallStatus.NotInstalled or InstallStatus.EncryptedPackage) return new(false, "No unpacked package to inspect.");
        var open = CanOpenLauncher(install);
        if (!open.Allowed) return open;
        if (!install!.HasCore) return new(false, "Inspect needs xsemu-core.exe, which the installed release doesn't include.");
        return new(true, "Runs \"xsemu-core inspect\", which reads the package and runs no game code.");
    }

    public static Process OpenLauncher(XsemuInstall install)
    {
        var decision = CanOpenLauncher(install);
        if (!decision.Allowed) throw new InvalidOperationException(decision.Reason);
        var psi = new ProcessStartInfo(install.LauncherExe!) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(install.LauncherExe!)! };
        Log.Info("Launch", $"Starting verified XSEmu launcher {install.Label}");
        return Process.Start(psi) ?? throw new InvalidOperationException("Windows did not start the launcher.");
    }

    public static async Task<string> InspectAsync(GameEntry game, XsemuInstall install, CancellationToken ct)
    {
        var decision = CanInspect(game, install);
        if (!decision.Allowed) throw new InvalidOperationException(decision.Reason);
        var psi = new ProcessStartInfo(install.CoreExe!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        psi.ArgumentList.Add("inspect");
        psi.ArgumentList.Add(game.Folder!);
        Log.Info("Launch", $"xsemu-core inspect {game.Folder}");
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start xsemu-core.");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw new TimeoutException("xsemu-core inspect took longer than 60 s."); }
        return $"exit code {p.ExitCode}\n\n{await stdout}\n{await stderr}".Trim();
    }
}
