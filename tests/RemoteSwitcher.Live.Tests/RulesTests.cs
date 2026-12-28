using RemoteSwitcher.Agent.Server;
using RemoteSwitcher.Protocol.Files;

namespace RemoteSwitcher.Live.Tests;

public class FileNameRulesTests
{
    [Theory]
    [InlineData("report.xlsx", true)]
    [InlineData("한글 파일 (1).txt", true)]
    [InlineData("noext", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData(@"..\evil.exe", false)]
    [InlineData("dir/file.txt", false)]
    [InlineData(@"C:\file.txt", false)]
    [InlineData("CON", false)]
    [InlineData("nul.txt", false)]
    [InlineData("com1.log", false)]
    [InlineData("trailing.", false)]
    [InlineData("trailing ", false)]
    [InlineData("a<b>.txt", false)]
    public void IsSafeFileName(string name, bool expected)
    {
        Assert.Equal(expected, FileNameRules.IsSafeFileName(name));
    }

    [Theory]
    [InlineData("a.txt", true)]
    [InlineData("폴더/하위/a.txt", true)]
    [InlineData(@"폴더\a.txt", true)]
    [InlineData("", false)]
    [InlineData("a/../b.txt", false)]
    [InlineData("/abs.txt", false)]
    [InlineData("a//b.txt", false)]
    [InlineData("C:/x.txt", false)]
    public void IsSafeRelativePath(string path, bool expected)
    {
        Assert.Equal(expected, FileNameRules.IsSafeRelativePath(path));
    }

    [Fact]
    public void MakeUnique_AppendsCounterBeforeExtension()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"D:\x\a.txt", @"D:\x\a (1).txt" };
        Assert.Equal(@"D:\x\a (2).txt", FileNameRules.MakeUnique(@"D:\x", "a.txt", existing.Contains));
        Assert.Equal(@"D:\x\b.txt", FileNameRules.MakeUnique(@"D:\x", "b.txt", existing.Contains));
    }
}

public class UserNameParserTests
{
    [Theory]
    [InlineData("admin", "admin", ".")]
    [InlineData(@".\admin", "admin", ".")]
    [InlineData(@"CORP\kim", "kim", "CORP")]
    [InlineData(@"MicrosoftAccount\me@outlook.com", "me@outlook.com", "MicrosoftAccount")]
    [InlineData("kim@corp.local", "kim@corp.local", null)]
    [InlineData("  admin  ", "admin", ".")]
    public void Parse(string input, string user, string? domain)
    {
        Assert.Equal((user, domain), UserNameParser.Parse(input));
    }
}

public class AuthLockoutTests
{
    [Fact]
    public void LocksAfterMaxFailures_AndUnlocksAfterDuration()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var lockout = new AuthLockout(3, TimeSpan.FromSeconds(60), () => now);

        lockout.RecordFailure("1.2.3.4");
        lockout.RecordFailure("1.2.3.4");
        Assert.False(lockout.IsLocked("1.2.3.4", out _));

        lockout.RecordFailure("1.2.3.4");
        Assert.True(lockout.IsLocked("1.2.3.4", out var remaining));
        Assert.Equal(TimeSpan.FromSeconds(60), remaining);
        Assert.False(lockout.IsLocked("5.6.7.8", out _));

        now = now.AddSeconds(61);
        Assert.False(lockout.IsLocked("1.2.3.4", out _));

        // After serving a lockout, a single new failure does not lock again
        lockout.RecordFailure("1.2.3.4");
        Assert.False(lockout.IsLocked("1.2.3.4", out _));
    }

    [Fact]
    public void Success_ResetsTheCount()
    {
        var lockout = new AuthLockout(2);
        lockout.RecordFailure("a");
        lockout.RecordSuccess("a");
        lockout.RecordFailure("a");
        Assert.False(lockout.IsLocked("a", out _));
    }

    [Fact]
    public void FailuresLongAgo_NoLongerCount()
    {
        // A couple of typos last week plus one today must not lock the owner out
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var lockout = new AuthLockout(3, TimeSpan.FromSeconds(60), () => now, failureWindow: TimeSpan.FromMinutes(15));
        lockout.RecordFailure("a");
        lockout.RecordFailure("a");

        now = now.AddMinutes(16);
        lockout.RecordFailure("a");

        Assert.False(lockout.IsLocked("a", out _));
    }

    [Fact]
    public void ForgottenSources_AreDropped()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var lockout = new AuthLockout(5, TimeSpan.FromSeconds(60), () => now, failureWindow: TimeSpan.FromMinutes(15));
        for (int i = 0; i < 5000; i++) lockout.RecordFailure($"10.0.{i / 256}.{i % 256}");

        now = now.AddMinutes(16);
        lockout.RecordFailure("1.2.3.4");

        Assert.True(lockout.TrackedSources < 100, $"{lockout.TrackedSources} sources still tracked");
    }
}
