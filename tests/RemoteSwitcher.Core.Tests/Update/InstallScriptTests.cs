using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Update;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Update;

// These start PowerShell, look at the process list and change PSModulePath for a moment, so they run alone
[CollectionDefinition("InstallScript", DisableParallelization = true)]
public sealed class InstallScriptCollection;

public sealed class PanelFactAttribute : FactAttribute
{
    public PanelFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("REMOTESWITCHER_PANEL_TEST") != "1")
            Skip = "Shows the install panel on screen; set REMOTESWITCHER_PANEL_TEST=1 to run it";
    }
}

/// <summary>A tiny program without a window that stands in for the app. Never named like the real one.</summary>
public sealed class FakeAppFixture : IDisposable
{
    private const string Source = """
        using System;
        using System.IO;
        using System.Reflection;
        using System.Threading;

        class FakeApp
        {
            static void Main(string[] args)
            {
                if (args.Length == 2 && args[0] == "sleep") { Thread.Sleep(int.Parse(args[1])); return; }
                string here = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                File.WriteAllText(Path.Combine(here, "arguments.txt"), string.Join(" ", args));
                string temp = Path.Combine(here, "launched.tmp");
                File.WriteAllText(temp, Environment.CurrentDirectory);
                File.Move(temp, Path.Combine(here, "launched.txt"));
            }
        }
        """;

    private readonly TempFolder _folder = new();

    public FakeAppFixture()
    {
        var source = _folder.File("fake.cs");
        File.WriteAllText(source, Source);
        ExePath = _folder.File("FakeSwitcher.exe");
        var compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
        var info = new ProcessStartInfo(compiler) { CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = _folder.Path };
        info.ArgumentList.Add("/nologo");
        info.ArgumentList.Add("/target:winexe");
        info.ArgumentList.Add($"/out:{ExePath}");
        info.ArgumentList.Add(source);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException(output);
    }

    public string ExePath { get; }

    public void Dispose() => _folder.Dispose();
}

/// <summary>
/// Runs the embedded install-update.ps1 the way the app does, against a batch file in place of msiexec. Nothing here
/// shows a window, installs anything or uses the names the real app uses.
/// </summary>
[Trait("Category", "Script")]
[Collection("InstallScript")]
public sealed class InstallScriptTests : IClassFixture<FakeAppFixture>, IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private static readonly string PowerShell =
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    private readonly FakeAppFixture _fake;
    private readonly TempFolder _folder = new();
    private readonly List<Process> _processes = [];
    private readonly List<UpdateLaunch> _launches = [];
    private readonly UpdateHelperArgs _args;

    public InstallScriptTests(FakeAppFixture fake)
    {
        _fake = fake;
        File.WriteAllText(_folder.File("fake-msiexec.cmd"),
            "@echo %* > \"%~dp0args.txt\"\r\n" +
            "@if defined FAKE_SLEEP ping -n %FAKE_SLEEP% 127.0.0.1 >nul\r\n" +
            "@echo done > \"%~dp0done.txt\"\r\n" +
            "@exit /b %FAKE_CODE%\r\n");
        var msi = _folder.File("RemoteSwitcher-Setup-1.4.0.msi");
        var content = "stands in for the installer"u8.ToArray();
        File.WriteAllBytes(msi, content);
        _args = new UpdateHelperArgs(
            AppPid: ExitedProcessId(),
            AppPath: _folder.File(UpdatePaths.ExeName), // not there, so nothing runs from it
            Msi: msi,
            Sha256: Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(),
            Version: "1.4.0",
            ResultPath: _folder.File("result.txt"),
            LogPath: _folder.File("update.log"),
            InstallLogPath: _folder.File("install.log"),
            Relaunch: false,
            InstallerProgram: _folder.File("fake-msiexec.cmd"),
            WaitSeconds: 20,
            NoPanel: true,
            MutexName: $@"Local\RS.Test.{Guid.NewGuid():N}",
            ReadyEventName: $@"Local\RS.Test.{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        foreach (var launch in _launches)
        {
            Stop(launch.Helper);
            launch.Dispose();
        }
        // Only processes these tests started themselves
        foreach (var process in _processes)
        {
            Stop(process);
            process.Dispose();
        }
        _folder.Dispose();
    }

    // ---------------------------------------------------------------- installing

    [Theory]
    [InlineData(0)]
    [InlineData(1603)]
    [InlineData(3010)]
    public async Task AppGone_RunsTheInstallerQuietly_AndRecordsItsExitCode(int exitCode)
    {
        var launch = Start(_args, exitCode);

        Assert.Equal($"{exitCode} 1.4.0", await ResultAsync(launch));
        Assert.Contains($"/i \"{_args.Msi}\" /qn /norestart /l*v \"{_args.InstallLogPath}\"", File.ReadAllText(ArgsFile));
        Assert.False(File.Exists(_folder.File("helper-error.txt")));
        Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d ", Log());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstallerMissingOrNotMatchingItsHash_IsNotRun(bool missing)
    {
        if (missing) File.Delete(_args.Msi);
        else File.AppendAllText(_args.Msi, "tampered");

        var launch = Start(_args);

        Assert.Equal("-2 1.4.0", await ResultAsync(launch));
        Assert.False(File.Exists(ArgsFile));
    }

    [Fact]
    public async Task InstallerProgramCannotStart_IsAHelperFailure_AndTheAppComesBack()
    {
        var appPath = InstallFakeApp();

        var launch = Start(_args with { InstallerProgram = _folder.File("nothing.exe"), AppPath = appPath, Relaunch = true });

        Assert.Equal("-1 1.4.0", await ResultAsync(launch));
        Assert.True(File.Exists(_folder.File("helper-error.txt")), Log());
        Assert.True(await AppearsAsync(LaunchedFile(appPath)), Log());
    }

    [Fact]
    public async Task PathsWithSpacesQuotesAndKorean_Work()
    {
        // A user name can put any of these into every path under the profile
        const string name = "사용자 o'brien 폴더";
        var folder = _folder.File(name);
        var appPath = InstallFakeApp(Path.Combine(name, "app"));
        var msi = Path.Combine(folder, Path.GetFileName(_args.Msi));
        File.Copy(_args.Msi, msi);
        var args = _args with
        {
            AppPath = appPath,
            Msi = msi,
            ResultPath = Path.Combine(folder, "result.txt"),
            LogPath = Path.Combine(folder, "update.log"),
            InstallLogPath = Path.Combine(folder, "install.log"),
            Relaunch = true
        };
        var info = UpdateHelper.CreateStartInfo(UpdateHelper.WriteScript(folder), UpdateHelper.WriteArgs(folder, args));
        info.Environment["FAKE_CODE"] = "0";

        var launch = Track(UpdateHelper.Launch(info, args.ReadyEventName));
        await FinishAsync(launch);

        Assert.Equal("0 1.4.0", File.ReadAllText(args.ResultPath));
        Assert.True(await AppearsAsync(LaunchedFile(appPath)), File.ReadAllText(args.LogPath));
        Assert.Equal(Path.GetDirectoryName(appPath), File.ReadAllText(LaunchedFile(appPath)), ignoreCase: true);
    }

    [Fact]
    public async Task FailureBeforeTheInstaller_LeavesNoLogOfAnEarlierOne()
    {
        File.WriteAllText(_args.InstallLogPath, "the last installation");
        File.AppendAllText(_args.Msi, "tampered");

        var launch = Start(_args);

        Assert.Equal("-2 1.4.0", await ResultAsync(launch));
        Assert.False(File.Exists(_args.InstallLogPath));
    }

    // Whichever asks for the app, the update or a user who tried to start it meanwhile: the installer may still be
    // at work, and an app started now would hold the files it replaces
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstallerThatDoesNotFinish_IsGivenUpOn_AndTheAppStaysClosed(bool startedMeanwhile)
    {
        var appPath = InstallFakeApp();
        var launch = Start(_args with { AppPath = appPath, Relaunch = !startedMeanwhile, InstallSeconds = 3 }, sleep: 8);
        Assert.True(await AppearsAsync(ArgsFile), Log());
        if (startedMeanwhile) UpdateHelper.RequestRelaunch(MarkerFile);

        Assert.Equal("-4 1.4.0", await ResultAsync(launch));
        Assert.False(File.Exists(DoneFile), "the helper waited for the installer after all");
        Assert.False(UpdateHelper.IsInstalling(_args.MutexName));
        // Left to finish, not killed. Waited for, so that nothing still runs in the folder when it is removed
        Assert.True(await AppearsAsync(DoneFile), Log());
        // The helper is gone by now, so an app it had started would have had the whole installation to report in
        Assert.False(File.Exists(LaunchedFile(appPath)), Log());
        Assert.DoesNotContain("started the app", Log());
        Assert.False(File.Exists(MarkerFile));
    }

    // ---------------------------------------------------------------- giving the helper up

    [Fact]
    public async Task Abandon_EndsAHelperThatStillWaitsForTheApp()
    {
        var app = Sleeper(40);
        var launch = Start(_args with { AppPid = app.Id });
        Assert.Equal(HelperWait.Ready, await Task.Run(() => launch.WaitReady(Patience)));

        UpdateHelper.Abandon(launch, _args.ResultPath);

        Assert.True(launch.Helper.HasExited);
        Assert.False(UpdateHelper.IsInstalling(_args.MutexName));
        Assert.False(File.Exists(_args.ResultPath));
        Assert.False(File.Exists(ArgsFile));
    }

    [Fact]
    public async Task Abandon_DropsTheResultOfAHelperThatAlreadyGaveUp()
    {
        var app = Sleeper(40);
        var launch = Start(_args with { AppPid = app.Id, WaitSeconds = 1 });
        Assert.Equal("-3 1.4.0", await ResultAsync(launch));

        UpdateHelper.Abandon(launch, _args.ResultPath);

        Assert.False(File.Exists(_args.ResultPath));
    }

    // ---------------------------------------------------------------- waiting for the app

    [Fact]
    public async Task AppStillRunning_IsWaitedFor()
    {
        var app = Sleeper(4);

        var launch = Start(_args with { AppPid = app.Id });

        Assert.Equal("0 1.4.0", await ResultAsync(launch));
        Assert.True(app.HasExited);
        Assert.True(File.GetLastWriteTime(ArgsFile) >= app.ExitTime, "installed while the app was running");
    }

    [Fact]
    public async Task AppDoesNotExit_NothingIsInstalledOrStarted()
    {
        var appPath = InstallFakeApp();
        var app = Sleeper(40);

        var launch = Start(_args with { AppPid = app.Id, AppPath = appPath, WaitSeconds = 1, Relaunch = true });

        Assert.Equal("-3 1.4.0", await ResultAsync(launch));
        Assert.False(File.Exists(ArgsFile));
        Assert.False(app.HasExited);
        await Task.Delay(2000);
        Assert.False(File.Exists(LaunchedFile(appPath)));
    }

    [Fact]
    public async Task AnotherCopyFromTheSamePath_IsWaitedFor()
    {
        var appPath = InstallFakeApp();
        var other = Run(appPath, "sleep", "4000");

        var launch = Start(_args with { AppPath = appPath.ToUpperInvariant() });

        Assert.Equal("0 1.4.0", await ResultAsync(launch));
        Assert.True(other.HasExited);
        Assert.True(File.GetLastWriteTime(ArgsFile) >= other.ExitTime, "installed while the app was running");
    }

    [Fact]
    public async Task AnotherCopyThatStays_StopsTheInstallation()
    {
        var appPath = InstallFakeApp();
        var other = Run(appPath, "sleep", "45000");

        var launch = Start(_args with { AppPath = appPath });

        Assert.Equal("-3 1.4.0", await ResultAsync(launch));
        Assert.False(File.Exists(ArgsFile));
        Assert.False(other.HasExited);
    }

    [Fact]
    public async Task SameProgramFromAnotherFolder_IsLeftAlone()
    {
        var other = Run(InstallFakeApp("elsewhere"), "sleep", "45000");

        var launch = Start(_args with { AppPath = InstallFakeApp() });

        Assert.Equal("0 1.4.0", await ResultAsync(launch));
        Assert.False(other.HasExited);
    }

    // ---------------------------------------------------------------- starting the app again

    [Theory]
    [InlineData(0)]
    [InlineData(1603)]
    public async Task Relaunch_StartsTheAppInItsFolder_WhateverTheInstallerSaid(int exitCode)
    {
        var appPath = InstallFakeApp();

        var launch = Start(_args with { AppPath = appPath, Relaunch = true }, exitCode);

        Assert.Equal($"{exitCode} 1.4.0", await ResultAsync(launch));
        Assert.True(await AppearsAsync(LaunchedFile(appPath)), Log());
        Assert.Equal(Path.GetDirectoryName(appPath), File.ReadAllText(LaunchedFile(appPath)), ignoreCase: true);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(UpdateHelper.AutomaticUpdateArgument, UpdateHelper.AutomaticUpdateArgument)]
    public async Task Relaunch_PassesTheQuietArgumentWhenThereIsOne(string? argument, string received)
    {
        var appPath = InstallFakeApp();

        var launch = Start(_args with { AppPath = appPath, Relaunch = true, QuietArgument = argument });

        await ResultAsync(launch);
        Assert.True(await AppearsAsync(LaunchedFile(appPath)), Log());
        Assert.Equal(received, File.ReadAllText(ArgumentsFile(appPath)));
    }

    [Fact]
    public async Task Relaunch_AfterTheUserTriedToStartTheApp_IsNotQuiet()
    {
        var appPath = InstallFakeApp();
        var launch = Start(_args with
        {
            AppPath = appPath, Relaunch = true, QuietArgument = UpdateHelper.AutomaticUpdateArgument
        }, sleep: 3);
        Assert.True(await AppearsAsync(ArgsFile), Log());

        UpdateHelper.RequestRelaunch(MarkerFile);

        await ResultAsync(launch);
        Assert.True(await AppearsAsync(LaunchedFile(appPath)), Log());
        Assert.Equal("", File.ReadAllText(ArgumentsFile(appPath)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoRelaunchAsked_TheAppStaysClosed_EvenWithAnOldMarker(bool oldMarker)
    {
        var appPath = InstallFakeApp();
        if (oldMarker) File.WriteAllText(MarkerFile, "");

        var launch = Start(_args with { AppPath = appPath });

        await ResultAsync(launch);
        await Task.Delay(2000);
        Assert.False(File.Exists(LaunchedFile(appPath)));
        Assert.False(File.Exists(MarkerFile));
    }

    [Fact]
    public async Task MarkerWrittenDuringTheInstallation_StartsTheApp()
    {
        var appPath = InstallFakeApp();
        var launch = Start(_args with { AppPath = appPath }, sleep: 3);
        Assert.True(await AppearsAsync(ArgsFile), Log());

        UpdateHelper.RequestRelaunch(MarkerFile);

        await ResultAsync(launch);
        Assert.True(await AppearsAsync(LaunchedFile(appPath)), Log());
        Assert.False(File.Exists(MarkerFile));
    }

    // ---------------------------------------------------------------- what the app sees

    [Fact]
    public async Task ReadySignal_IsGivenEvenWithoutThePanel()
    {
        var launch = Start(_args, sleep: 2);

        Assert.Equal(HelperWait.Ready, await Task.Run(() => launch.WaitReady(Patience)));
        await ResultAsync(launch);
    }

    [Fact]
    public async Task HelperThatCannotRunItsScript_IsSeenToExit()
    {
        var info = UpdateHelper.CreateStartInfo(_folder.File("missing.ps1"), UpdateHelper.WriteArgs(_folder.Path, _args));
        var launch = Track(UpdateHelper.Launch(info, _args.ReadyEventName));

        Assert.Equal(HelperWait.HelperExited, await Task.Run(() => launch.WaitReady(Patience)));
        Assert.False(File.Exists(_args.ResultPath));
    }

    [Fact]
    public void HelperThatSaysNothing_TimesOut()
    {
        var info = new ProcessStartInfo("cmd.exe") { CreateNoWindow = true };
        info.ArgumentList.Add("/c");
        info.ArgumentList.Add("ping -n 40 127.0.0.1 >nul");
        var launch = Track(UpdateHelper.Launch(info, _args.ReadyEventName));

        Assert.Equal(HelperWait.TimedOut, launch.WaitReady(TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task WhileInstalling_TheAppCanTellThatItIs()
    {
        var launch = Start(_args, sleep: 3);
        Assert.True(await AppearsAsync(ArgsFile), Log());

        Assert.True(UpdateHelper.IsInstalling(_args.MutexName));
        await ResultAsync(launch);
        Assert.False(UpdateHelper.IsInstalling(_args.MutexName));
    }

    [Fact]
    public async Task SecondHelper_LeavesEverythingToTheFirst()
    {
        File.WriteAllText(MarkerFile, "");
        File.WriteAllText(_args.InstallLogPath, "of the first one");
        using var first = new HeldMutex(_args.MutexName);

        var launch = Start(_args);

        Assert.Equal(HelperWait.HelperExited, await Task.Run(() => launch.WaitReady(Patience)));
        Assert.False(File.Exists(_args.ResultPath));
        Assert.False(File.Exists(ArgsFile));
        Assert.True(File.Exists(MarkerFile));
        Assert.True(File.Exists(_args.InstallLogPath));
    }

    [Fact]
    public async Task TryStart_ClearsTheLastResult_AndRunsTheHelper()
    {
        File.WriteAllText(_args.ResultPath, "1603 1.3.0");

        var launch = UpdateHelper.TryStart(_folder.Path, _args, out var error);

        Assert.Null(error);
        Assert.NotNull(launch);
        Track(launch);
        Assert.False(File.Exists(_args.ResultPath));
        Assert.Equal("0 1.4.0", await ResultAsync(launch));
    }

    // ---------------------------------------------------------------- the machine it runs on

    [Theory]
    [InlineData("Restricted")]
    [InlineData("AllSigned")]
    public async Task StrictExecutionPolicy_DoesNotStopTheHelper(string policy)
    {
        var launch = Start(_args, configure: info =>
        {
            info.ArgumentList.Insert(0, policy);
            info.ArgumentList.Insert(0, "-ExecutionPolicy");
        });

        Assert.Equal("0 1.4.0", await ResultAsync(launch));
    }

    [Fact]
    public async Task ModulePathLeftByPowerShell7_DoesNotReachTheHelper()
    {
        // Stands in for the PowerShell 7 modules, which Windows PowerShell 5.1 finds first and cannot load
        var modules = _folder.File("modules");
        var module = Path.Combine(modules, "Microsoft.PowerShell.Utility");
        Directory.CreateDirectory(module);
        File.WriteAllText(Path.Combine(module, "Microsoft.PowerShell.Utility.psd1"),
            "@{ ModuleVersion = '7.0.0.0'; RootModule = 'missing.dll'; " +
            "FunctionsToExport = 'Get-FileHash'; CmdletsToExport = 'ConvertFrom-Json', 'Get-Date', 'Add-Type' }");

        var before = Environment.GetEnvironmentVariable("PSModulePath");
        UpdateLaunch launch;
        try
        {
            Environment.SetEnvironmentVariable("PSModulePath", modules);
            launch = Start(_args);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSModulePath", before);
        }

        Assert.Equal("0 1.4.0", await ResultAsync(launch));
    }

    // ---------------------------------------------------------------- the script itself

    [Fact]
    public async Task Script_ParsesInWindowsPowerShell_AndTakesExactlyWhatIsWritten()
    {
        var script = UpdateHelper.WriteScript(_folder.Path);

        var output = await PowerShellAsync($$"""
            $errors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{script}}', [ref]$null, [ref]$errors)
            foreach ($e in $errors) { "error: $e" }
            foreach ($p in $ast.ParamBlock.Parameters) { $p.Name.VariablePath.UserPath }
            """);

        // A name that differs would be ignored silently and the script's default used instead
        Assert.Equal(
            typeof(UpdateHelperArgs).GetProperties().Select(property => property.Name).Order(StringComparer.Ordinal),
            output.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task PanelSource_CompilesInWindowsPowerShell()
    {
        var script = UpdateHelper.WriteScript(_folder.Path);

        var output = await PowerShellAsync($$"""
            $text = Get-Content -LiteralPath '{{script}}' -Raw -Encoding UTF8
            $source = [regex]::Match($text, "(?ms)^\`$panelSource = @'\r?\n(.*?)\r?\n'@").Groups[1].Value
            Add-Type -TypeDefinition $source -ReferencedAssemblies System.Windows.Forms, System.Drawing
            [RemoteSwitcher.Update.InstallPanel].Name
            """);

        Assert.Equal(new[] { "InstallPanel" }, output);
    }

    [PanelFact]
    public async Task Panel_IsUpWhileInstalling()
    {
        var launch = Start(_args with { NoPanel = false }, sleep: 5);

        Assert.Equal(HelperWait.Ready, await Task.Run(() => launch.WaitReady(Patience)));
        Assert.Equal("0 1.4.0", await ResultAsync(launch));
        Assert.DoesNotContain("panel", Log(), StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- helpers

    private string ArgsFile => _folder.File("args.txt");

    private string MarkerFile => _folder.File("relaunch.flag");

    private string DoneFile => _folder.File("done.txt");

    private static string ArgumentsFile(string appPath) => Path.Combine(Path.GetDirectoryName(appPath)!, "arguments.txt");

    private static string LaunchedFile(string appPath) => Path.Combine(Path.GetDirectoryName(appPath)!, "launched.txt");

    private string Log() => File.Exists(_args.LogPath) ? File.ReadAllText(_args.LogPath) : "(no log)";

    private UpdateLaunch Start(UpdateHelperArgs args, int exitCode = 0, int? sleep = null, Action<ProcessStartInfo>? configure = null)
    {
        var info = UpdateHelper.CreateStartInfo(UpdateHelper.WriteScript(_folder.Path), UpdateHelper.WriteArgs(_folder.Path, args));
        info.Environment["FAKE_CODE"] = exitCode.ToString(CultureInfo.InvariantCulture);
        if (sleep is { } seconds) info.Environment["FAKE_SLEEP"] = (seconds + 1).ToString(CultureInfo.InvariantCulture);
        configure?.Invoke(info);
        return Track(UpdateHelper.Launch(info, args.ReadyEventName));
    }

    private UpdateLaunch Track(UpdateLaunch launch)
    {
        _launches.Add(launch);
        return launch;
    }

    private async Task FinishAsync(UpdateLaunch launch)
    {
        using var patience = new CancellationTokenSource(Patience);
        try
        {
            await launch.Helper.WaitForExitAsync(patience.Token);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"The helper did not finish in time.\n{Log()}");
        }
    }

    private async Task<string> ResultAsync(UpdateLaunch launch)
    {
        await FinishAsync(launch);
        Assert.True(File.Exists(_args.ResultPath), $"No result file.\n{Log()}");
        return File.ReadAllText(_args.ResultPath);
    }

    private static async Task<bool> AppearsAsync(string path)
    {
        var clock = Stopwatch.StartNew();
        while (!File.Exists(path))
        {
            if (clock.Elapsed > Patience) return false;
            await Task.Delay(50);
        }
        return true;
    }

    /// <summary>Puts the stand-in where the helper is told the app is.</summary>
    private string InstallFakeApp(string folder = "app")
    {
        Directory.CreateDirectory(_folder.File(folder));
        var path = _folder.File(Path.Combine(folder, "FakeSwitcher.exe"));
        File.Copy(_fake.ExePath, path);
        return path;
    }

    private Process Run(string file, params string[] arguments)
    {
        var info = new ProcessStartInfo(file) { CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        var process = Process.Start(info)!;
        _processes.Add(process);
        return process;
    }

    private Process Sleeper(int seconds) => Run("cmd.exe", "/c", $"ping -n {seconds + 1} 127.0.0.1 >nul");

    // The open handle keeps the id from being given to another process
    private int ExitedProcessId()
    {
        var process = Run("cmd.exe", "/c", "exit 0");
        process.WaitForExit();
        return process.Id;
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Already gone
        }
    }

    private static async Task<string[]> PowerShellAsync(string command)
    {
        var info = new ProcessStartInfo(PowerShell) { CreateNoWindow = true, RedirectStandardOutput = true };
        var wrapped = "$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; try {\n" + command
            + "\n} catch { \"failed: $_\" }";
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-EncodedCommand");
        info.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped)));
        info.Environment.Remove("PSModulePath");

        using var process = Process.Start(info)!;
        try
        {
            using var patience = new CancellationTokenSource(Patience);
            var output = await process.StandardOutput.ReadToEndAsync(patience.Token);
            await process.WaitForExitAsync(patience.Token);
            return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        finally
        {
            Stop(process);
        }
    }
}
