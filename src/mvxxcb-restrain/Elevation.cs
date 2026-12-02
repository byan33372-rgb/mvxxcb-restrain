using System.Diagnostics;

namespace MvxxcbRestrain;

/// <summary>
/// Automatic elevation for manual launches. The intended deployment path is
/// the logon scheduled task registered by register-task.ps1 (runs Highest, no
/// UAC prompt). But a manual launch from the desktop shortcut as a normal
/// user wins the single-instance mutex and then silently runs WITHOUT admin -
/// field logs showed whole game sessions with "running elevated: False" and
/// zero protection. On startup, a non-elevated instance therefore hands off:
///   1. scheduled task registered -> start it via a delayed detached helper
///      (the helper waits for our mutex to be released; no UAC prompt);
///   2. no task -> relaunch self with ShellExecute "runas" (UAC prompt) and
///      the --elevated-child flag, which makes the child wait a few seconds
///      for the dying parent's mutex.
/// Escape hatches: --selftest (headless sandbox, handled earlier) and
/// --no-elevate (stay non-elevated deliberately).
/// </summary>
public static class Elevation
{
    private const string TaskName = "mvxxcb-restrain";

    /// <summary>True when the logon scheduled task is registered (any state).</summary>
    public static bool ScheduledTaskExists()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks", $"/query /tn \"{TaskName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p is null) return false;
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(); } catch { }
                return false;
            }
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Start the scheduled task through a detached helper that waits ~1s first,
    /// so our single-instance mutex is released by the time the elevated
    /// instance boots and checks it.
    /// </summary>
    public static bool HandOffToTask()
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe",
                "/c timeout /t 1 /nobreak >nul & schtasks /run /tn \"" + TaskName + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            Process.Start(psi)?.Dispose();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Relaunch self with a UAC prompt; false when the user declines.</summary>
    public static bool RelaunchElevated()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) return false;
            Process.Start(new ProcessStartInfo(exe, "--elevated-child")
            {
                UseShellExecute = true,
                Verb = "runas",
            })?.Dispose();
            return true;
        }
        catch
        {
            return false; // user canceled the UAC prompt
        }
    }

    /// <summary>Try every handoff path; returns a human answer for the log.</summary>
    public static string HandOffToElevatedInstance()
    {
        if (ScheduledTaskExists() && HandOffToTask())
            return $"scheduled task '{TaskName}' started (no UAC prompt)";
        if (RelaunchElevated())
            return "relaunched via UAC prompt";
        return "failed (no scheduled task and UAC declined) - continuing non-elevated";
    }
}
