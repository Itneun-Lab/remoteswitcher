using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using RemoteSwitcher.Core.Update;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Update;

/// <summary>Everything about the helper that needs no process. The script itself is in <see cref="InstallScriptTests"/>.</summary>
public sealed class UpdateHelperTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static string NewName() => $@"Local\RS.Test.{Guid.NewGuid():N}";

    private static UpdateHelperArgs SampleArgs(string? installer = null) => new(
        1234, @"C:\app\RemoteSwitcher.App.exe", @"C:\u\setup.msi", "abc", "1.4.0",
        @"C:\u\result.txt", @"C:\u\update.log", @"C:\u\install.log", Relaunch: true, InstallerProgram: installer);

    // ---------------------------------------------------------------- result file

    [Theory]
    [InlineData("0 1.4.0", 0)]
    [InlineData("3010 1.4.0", 3010)]
    [InlineData("-3 1.4.0\r\n", -3)]
    public void TakeResult_WellFormed_IsReadOnce(string text, int code)
    {
        var path = _folder.File("result.txt");
        File.WriteAllText(path, text);

        Assert.Equal(new UpdateResult(code, new Version(1, 4, 0)), UpdateHelper.TakeResult(path));
        Assert.False(File.Exists(path));
        Assert.Null(UpdateHelper.TakeResult(path));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("zero 1.4.0")]
    [InlineData("0 soon")]
    [InlineData("0 1.4.0 extra")]
    public void TakeResult_Malformed_IsNullAndRemoved(string text)
    {
        var path = _folder.File("result.txt");
        File.WriteAllText(path, text);

        Assert.Null(UpdateHelper.TakeResult(path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void TakeResult_NoFile_IsNull()
    {
        Assert.Null(UpdateHelper.TakeResult(_folder.File(Path.Combine("missing", "result.txt"))));
    }

    [Theory]
    [InlineData(0, "1.4.0", true)]
    [InlineData(3010, "1.4.0", true)]
    [InlineData(0, "1.4.0.0", true)]
    [InlineData(0, "1.3.9", false)]
    [InlineData(1603, "1.4.0", false)]
    [InlineData(-1, "1.4.0", false)]
    public void IsSuccess_NeedsAGoodCodeAndTheNewVersionRunning(int code, string running, bool expected)
    {
        var result = new UpdateResult(code, new Version(1, 4, 0));

        Assert.Equal(expected, UpdateHelper.IsSuccess(result, Version.Parse(running)));
    }

    [Theory]
    [InlineData(-4, "1.4.0", false, true)]  // the installer finished after the helper stopped waiting
    [InlineData(-4, "1.3.9", false, false)]
    [InlineData(-4, "1.4.0", true, false)]  // 1.4.0-rc.1 was to be replaced by 1.4.0, and still runs
    [InlineData(-3, "1.4.0", false, false)]
    public void IsSuccess_AfterAnInstallerThatOutlivedTheWait_AsksTheRunningBuild(int code, string running,
        bool runningIsPreRelease, bool expected)
    {
        var result = new UpdateResult(code, new Version(1, 4, 0));

        Assert.Equal(expected, UpdateHelper.IsSuccess(result, Version.Parse(running), runningIsPreRelease));
    }

    // ---------------------------------------------------------------- what gets run

    [Fact]
    public void CreateStartInfo_RunsTheBootstrapAsAnEncodedCommand()
    {
        const string script = @"C:\updates\install-update.ps1";
        const string args = @"C:\updates\install-update.json";

        var info = UpdateHelper.CreateStartInfo(script, args);

        Assert.EndsWith(@"\WindowsPowerShell\v1.0\powershell.exe", info.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-EncodedCommand" }, info.ArgumentList.Take(5));
        Assert.Equal(6, info.ArgumentList.Count);
        var command = Encoding.Unicode.GetString(Convert.FromBase64String(info.ArgumentList[5]));
        Assert.Equal(UpdateHelper.BuildBootstrap(script, args), command);
        Assert.Contains(script, command);
        Assert.Contains(args, command);
        Assert.False(info.Environment.ContainsKey("PSModulePath"));
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
    }

    [Fact]
    public void BuildBootstrap_QuotesInPaths_AreDoubled()
    {
        var command = UpdateHelper.BuildBootstrap(@"C:\it's here\a.ps1", "C:\\it\u2019s there\\a.json");

        Assert.Contains(@"'C:\it''s here\a.ps1'", command);
        Assert.Contains("'C:\\it\u2019\u2019s there\\a.json'", command);
        Assert.DoesNotContain("\n", command);
    }

    [Fact]
    public void WriteScript_WritesTheScriptWithOneByteOrderMark()
    {
        var path = UpdateHelper.WriteScript(_folder.File("updates"));

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3));
        Assert.NotEqual(0xEF, bytes[3]);
        Assert.Equal("install-update.ps1", Path.GetFileName(path));
        Assert.Contains("param(", File.ReadAllText(path));
    }

    [Fact]
    public void WriteArgs_NamesTheValuesAsTheScriptDoes_AndLeavesOutAnUnsetInstaller()
    {
        var bytes = File.ReadAllBytes(UpdateHelper.WriteArgs(_folder.Path, SampleArgs()));

        Assert.Equal((byte)'{', bytes[0]);
        using var json = JsonDocument.Parse(bytes);
        Assert.Equal(1234, json.RootElement.GetProperty("AppPid").GetInt32());
        Assert.Equal(@"C:\app\RemoteSwitcher.App.exe", json.RootElement.GetProperty("AppPath").GetString());
        Assert.True(json.RootElement.GetProperty("Relaunch").GetBoolean());
        Assert.False(json.RootElement.TryGetProperty("InstallerProgram", out _));
    }

    [Fact]
    public void WriteArgs_InstallerSet_IsWritten()
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(UpdateHelper.WriteArgs(_folder.Path, SampleArgs(@"C:\fake.cmd"))));

        Assert.Equal(@"C:\fake.cmd", json.RootElement.GetProperty("InstallerProgram").GetString());
    }

    [Fact]
    public void ArgsFor_UsesThePerUserUpdateFilesAndTheRealNames()
    {
        var package = new UpdatePackage(new Version(1, 4, 0), @"C:\u\setup.msi", "abc");

        var args = UpdateHelper.ArgsFor(package, 42, @"C:\app\x.exe", relaunch: true);

        Assert.Equal(new UpdateHelperArgs(42, @"C:\app\x.exe", @"C:\u\setup.msi", "abc", "1.4.0",
            UpdatePaths.ResultPath, UpdatePaths.HelperLogPath, UpdatePaths.InstallLogPath, Relaunch: true), args);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "--after-auto-update")]
    public void ArgsFor_OnlyAnAutomaticInstallation_AsksForAQuietStart(bool automatic, string? argument)
    {
        var package = new UpdatePackage(new Version(1, 4, 0), @"C:\u\setup.msi", "abc");

        var args = UpdateHelper.ArgsFor(package, 42, @"C:\app\x.exe", relaunch: true, automatic);

        Assert.Equal(argument, args.QuietArgument);
        Assert.Equal(20 * 60, args.InstallSeconds);
    }

    [Fact]
    public void TryStart_FolderCannotBeMade_GivesTheReason()
    {
        var file = _folder.File("not-a-folder");
        File.WriteAllText(file, "x");
        var args = SampleArgs() with { ResultPath = Path.Combine(file, "result.txt"), ReadyEventName = NewName() };

        var launch = UpdateHelper.TryStart(file, args, out var error);

        Assert.Null(launch);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    // ---------------------------------------------------------------- running installation

    [Fact]
    public void IsInstalling_FollowsWhetherSomeoneHoldsTheMutex()
    {
        var name = NewName();
        using var keepsItExisting = new Mutex(false, name);

        using (new HeldMutex(name))
        {
            Assert.True(UpdateHelper.IsInstalling(name));
        }

        Assert.False(UpdateHelper.IsInstalling(name));
        // Looking must not leave it held
        using (new HeldMutex(name)) Assert.True(UpdateHelper.IsInstalling(name));
    }

    [Fact]
    public void IsInstalling_NoSuchMutex_IsFalse()
    {
        Assert.False(UpdateHelper.IsInstalling(NewName()));
    }

    [Fact]
    public void IsInstalling_AbandonedByADeadHelper_IsFalse()
    {
        var name = NewName();
        using var keepsItExisting = new Mutex(false, name);
        var helper = new Thread(() => new Mutex(false, name).WaitOne());
        helper.Start();
        helper.Join();

        Assert.False(UpdateHelper.IsInstalling(name));
        Assert.False(UpdateHelper.IsInstalling(name));
    }

    [Fact]
    public void RequestRelaunch_CreatesTheMarkerAndItsFolder()
    {
        var marker = _folder.File(Path.Combine("updates", "relaunch.flag"));

        UpdateHelper.RequestRelaunch(marker);

        Assert.True(File.Exists(marker));
    }
}
