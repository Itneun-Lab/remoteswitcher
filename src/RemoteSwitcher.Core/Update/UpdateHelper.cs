using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace RemoteSwitcher.Core.Update;

/// <summary>What became of the helper in the time the app was willing to wait for it.</summary>
public enum HelperWait { Ready, TimedOut, HelperExited }

/// <summary>The parameters of install-update.ps1; the names here are the names there.</summary>
public sealed record UpdateHelperArgs(
    int AppPid, string AppPath, string Msi, string Sha256, string Version,
    string ResultPath, string LogPath, string InstallLogPath, bool Relaunch,
    string? InstallerProgram = null, int WaitSeconds = 60, bool NoPanel = false,
    string MutexName = UpdateHelper.UpdatingMutexName,
    string ReadyEventName = UpdateHelper.PanelReadyEventName,
    string? QuietArgument = null, int InstallSeconds = UpdateHelper.InstallTimeoutSeconds);

/// <summary>A started helper. The app stays open until <see cref="WaitReady"/> says the helper is showing its panel.</summary>
public sealed class UpdateLaunch : IDisposable
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);
    private readonly EventWaitHandle _ready;

    internal UpdateLaunch(Process helper, EventWaitHandle ready)
    {
        Helper = helper;
        _ready = ready;
    }

    public Process Helper { get; }

    /// <summary>Blocks for up to <paramref name="max"/>; call it off the UI thread.</summary>
    public HelperWait WaitReady(TimeSpan max)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (_ready.WaitOne(0)) return HelperWait.Ready;
            // Looked at again after seeing the exit: the signal may have come just before it
            if (Helper.HasExited) return _ready.WaitOne(0) ? HelperWait.Ready : HelperWait.HelperExited;
            var left = max - clock.Elapsed;
            if (left <= TimeSpan.Zero) return HelperWait.TimedOut;
            _ready.WaitOne(left < Poll ? left : Poll);
        }
    }

    /// <summary>Lets go of the helper; it keeps running.</summary>
    public void Dispose()
    {
        _ready.Dispose();
        Helper.Dispose();
    }
}

/// <summary>
/// Starts the PowerShell script that installs an update after the app has exited, and reads what it left behind.
/// The app cannot do this itself: the installer replaces the files the app runs from.
/// </summary>
public static class UpdateHelper
{
    public const string UpdatingMutexName = @"Local\RemoteSwitcher.Updating";
    public const string PanelReadyEventName = @"Local\RemoteSwitcher.UpdatePanelReady";

    /// <summary>
    /// How long the helper waits for the installer. While it waits it holds <see cref="UpdatingMutexName"/>, and the
    /// app cannot be started.
    /// </summary>
    public const int InstallTimeoutSeconds = 20 * 60;

    /// <summary>Given to the app started again after an installation nobody asked for: it must not come forward.</summary>
    public const string AutomaticUpdateArgument = "--after-auto-update";

    private const string ScriptResource = "RemoteSwitcher.Core.Update.install-update.ps1";
    private static readonly JsonSerializerOptions ArgsJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static string WriteScript(string folder)
    {
        using var resource = typeof(UpdateHelper).Assembly.GetManifestResourceStream(ScriptResource)
            ?? throw new InvalidOperationException("설치 도우미 스크립트가 없습니다.");
        using var reader = new StreamReader(resource, Encoding.UTF8);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "install-update.ps1");
        // With a byte order mark Windows PowerShell 5.1 cannot take the Korean text for the ANSI code page
        File.WriteAllText(path, reader.ReadToEnd(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return path;
    }

    public static string WriteArgs(string folder, UpdateHelperArgs args)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "install-update.json");
        File.WriteAllText(path, JsonSerializer.Serialize(args, ArgsJson), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    /// <summary>
    /// The command that runs the script with the values in the JSON file. Running the text as a script block is not
    /// subject to the execution policy, which may forbid script files.
    /// </summary>
    public static string BuildBootstrap(string scriptPath, string argsPath) =>
        "$ErrorActionPreference='Stop'; "
        + $"$o = Get-Content -LiteralPath {Quote(argsPath)} -Raw -Encoding UTF8 | ConvertFrom-Json; "
        + "$h = @{}; foreach ($p in $o.PSObject.Properties) { $h[$p.Name] = $p.Value }; "
        + $"& ([scriptblock]::Create((Get-Content -LiteralPath {Quote(scriptPath)} -Raw -Encoding UTF8))) @h";

    public static ProcessStartInfo CreateStartInfo(string scriptPath, string argsPath)
    {
        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            // Not the install folder, which the helper would hold open while the installer replaces it
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(scriptPath))!
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-WindowStyle");
        info.ArgumentList.Add("Hidden");
        info.ArgumentList.Add("-EncodedCommand");
        info.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(BuildBootstrap(scriptPath, argsPath))));
        // Left by PowerShell 7 it points Windows PowerShell 5.1 at modules it cannot load
        info.Environment.Remove("PSModulePath");
        return info;
    }

    /// <summary>
    /// Starts installing <paramref name="package"/>. The helper waits for process <paramref name="appPid"/> to exit,
    /// so the caller shuts the app down once <see cref="UpdateLaunch.WaitReady"/> returns. Null with the reason in
    /// <paramref name="error"/> when it could not be started. <paramref name="automatic"/>: the app decided to install,
    /// the user did not.
    /// </summary>
    public static UpdateLaunch? TryStart(UpdatePackage package, int appPid, string appPath, bool relaunch, bool automatic,
        out string? error) =>
        TryStart(UpdatePaths.Folder, ArgsFor(package, appPid, appPath, relaunch, automatic), out error);

    internal static UpdateHelperArgs ArgsFor(UpdatePackage package, int appPid, string appPath, bool relaunch,
        bool automatic = false) => new(
        appPid, appPath, package.MsiPath, package.Sha256, UpdateFeed.Format(package.Version),
        UpdatePaths.ResultPath, UpdatePaths.HelperLogPath, UpdatePaths.InstallLogPath, relaunch,
        QuietArgument: automatic ? AutomaticUpdateArgument : null);

    /// <summary>
    /// For a helper whose app is staying after all: ends it and drops what it may have left. Call it only from the
    /// process the helper waits for: while that runs, the helper has not started the installer.
    /// </summary>
    public static void Abandon(UpdateLaunch launch, string? resultPath = null)
    {
        try
        {
            launch.Helper.Kill();
            launch.Helper.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // It has already ended
        }
        // It may have given up waiting (-3): left there, the next start would report that failure and automatic mode
        // would never install the version
        TakeResult(resultPath);
    }

    internal static UpdateLaunch? TryStart(string folder, UpdateHelperArgs args, out string? error)
    {
        try
        {
            Directory.CreateDirectory(folder);
            // So that the next start cannot take the last update's result for this one's
            File.Delete(args.ResultPath);
            var info = CreateStartInfo(WriteScript(folder), WriteArgs(folder, args));
            var launch = Launch(info, args.ReadyEventName);
            error = null;
            return launch;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
            or InvalidOperationException or WaitHandleCannotBeOpenedException)
        {
            error = ex.Message;
            return null;
        }
    }

    internal static UpdateLaunch Launch(ProcessStartInfo info, string readyEventName)
    {
        // Created before the helper starts, so its signal cannot come while nobody holds the event
        var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyEventName);
        try
        {
            ready.Reset();
            var helper = Process.Start(info) ?? throw new InvalidOperationException("PowerShell을 시작하지 못했습니다.");
            return new UpdateLaunch(helper, ready);
        }
        catch
        {
            ready.Dispose();
            throw;
        }
    }

    /// <summary>Reads the result of the last installation once. Null when there is none, or it cannot be read.</summary>
    public static UpdateResult? TakeResult(string? resultPath = null)
    {
        var path = resultPath ?? UpdatePaths.ResultPath;
        try
        {
            if (!File.Exists(path)) return null;
            var words = File.ReadAllText(path).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            File.Delete(path);
            return words.Length == 2
                && int.TryParse(words[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code)
                && UpdateFeed.ParseVersion(words[1]) is { } target
                    ? new UpdateResult(code, target)
                    : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The installer said it worked (3010: after a restart) and the new version is the one running. An installer that
    /// outlived the wait (-4) may still have finished, which only the running build can tell. A target is never a
    /// pre-release, so a pre-release with the same numbers is the build that was to be replaced.
    /// </summary>
    public static bool IsSuccess(UpdateResult result, Version running, bool runningIsPreRelease = false) =>
        (result.Code is 0 or 3010 || (result.Code == -4 && !runningIsPreRelease))
        && UpdateFeed.ThreeFields(result.Target) == UpdateFeed.ThreeFields(running);

    /// <summary>Whether a helper is installing now. An app started then has to get out of the installer's way.</summary>
    public static bool IsInstalling(string mutexName = UpdatingMutexName)
    {
        try
        {
            if (!Mutex.TryOpenExisting(mutexName, out var mutex)) return false;
            using (mutex)
            {
                try
                {
                    if (!mutex.WaitOne(0)) return true;
                }
                catch (AbandonedMutexException)
                {
                    // The helper died holding it; it is ours now and released below
                }
                mutex.ReleaseMutex();
                return false;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // It is there, held by a process with more rights than this one
            return true;
        }
    }

    /// <summary>Asks the running helper to start the app once the installation is over.</summary>
    public static void RequestRelaunch(string? markerPath = null)
    {
        var path = Path.GetFullPath(markerPath ?? UpdatePaths.RelaunchMarkerPath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The user can start the app again when the installation has finished
        }
    }

    // PowerShell ends a single-quoted string at the typographic quotes too; each is escaped by doubling
    private static string Quote(string value)
    {
        var quoted = new StringBuilder("'");
        foreach (var c in value)
        {
            quoted.Append(c);
            if (c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B') quoted.Append(c);
        }
        return quoted.Append('\'').ToString();
    }
}
