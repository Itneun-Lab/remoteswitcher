using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using RemoteSwitcher.Agent;
using RemoteSwitcher.Agent.Native;
using RemoteSwitcher.Agent.Server;

namespace RemoteSwitcher.Live.Tests;

/// <summary>The real ones work in a temporary folder, never in %ProgramData%.</summary>
public class DataDirectorySecurityTests : IDisposable
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

    /// <summary>
    /// What %ProgramData% hands down, without its CREATOR OWNER: SYSTEM and Administrators everything, Users read and
    /// run, and adding to folders. %TEMP% would give the person running the tests full control of every file.
    /// </summary>
    private const string LikeProgramData = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)(A;CI;0x116;;;BU)";

    private readonly string _base = Path.Combine(Path.GetTempPath(), "rs-datadir-" + Guid.NewGuid().ToString("N"));
    private readonly string _data;

    public DataDirectorySecurityTests()
    {
        _data = Path.Combine(_base, "data");
        Directory.CreateDirectory(_base);
        if (Elevation.SkipReason == null) SetAccess(_base, LikeProgramData);
    }

    /// <summary>Fails the test rather than leave a locked-down folder in %TEMP%.</summary>
    public void Dispose()
    {
        if (Elevation.SkipReason != null) Remove(_base); // nothing gets locked down then
        else FileHandles.WithBackupPrivileges(() => Remove(_base));
    }

    /// <summary>Deletes what a test left, however it was locked down. A link is removed itself, never followed.</summary>
    private static void Remove(string path)
    {
        var attributes = File.GetAttributes(path);
        bool folder = attributes.HasFlag(FileAttributes.Directory);
        if (Elevation.SkipReason == null) Unlock(path);
        if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        if (folder && !attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            foreach (string entry in Directory.GetFileSystemEntries(path)) Remove(entry);
        }

        if (folder) Directory.Delete(path);
        else File.Delete(path);
    }

    private static void Unlock(string path)
    {
        var security = new DirectorySecurity();
        security.SetOwner(Administrators);
        security.SetSecurityDescriptorSddlForm($"D:P(A;;FA;;;BA)(A;;FA;;;{CurrentUser.Value})", AccessControlSections.Access);
        using var parent = FileHandles.OpenFolderByPath(Path.GetDirectoryName(path)!);
        using var handle = FileHandles.TryOpen(parent, Path.GetFileName(path),
            FileHandles.ReadControl | FileHandles.WriteDac | FileHandles.WriteOwner, path);
        if (handle != null) FileHandles.SetSecurity(handle, security.GetSecurityDescriptorBinaryForm(), path);
    }

    private static SecurityIdentifier CurrentUser => WindowsIdentity.GetCurrent().User!;

    /// <summary>Run like the service does it: it has the backup privileges, but they are not on.</summary>
    private static IReadOnlyList<SetAside> Prepare(string path, Action<PrepareStage, string>? between = null) =>
        WithoutBackupPrivileges(() => DataDirectorySecurity.Prepare(path, between));

    [Theory]
    [InlineData("S-1-5-18", true)] // SYSTEM
    [InlineData("S-1-5-32-544", true)] // Administrators
    [InlineData("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", true)] // TrustedInstaller
    [InlineData("S-1-5-32-545", false)] // Users
    [InlineData("S-1-1-0", false)] // Everyone
    [InlineData("S-1-5-19", false)] // LocalService
    [InlineData("S-1-5-21-1-2-3-500", false)] // some account
    public void IsTrustedAccount_OnlySystemAdministratorsAndTrustedInstaller(string sid, bool expected)
    {
        Assert.Equal(expected, DataDirectorySecurity.IsTrustedAccount(new SecurityIdentifier(sid)));
    }

    [Fact]
    public void IsTrustedAccount_UnknownOwner_IsNotTrusted()
    {
        Assert.False(DataDirectorySecurity.IsTrustedAccount(null));
    }

    // ------------------------------------------------------------------ what is kept and what is set aside

    [FactWhenElevated]
    public void Prepare_MissingFolder_IsCreatedForSystemAndAdministratorsOnly()
    {
        var setAside = Prepare(_data);

        Assert.Empty(setAside);
        AssertRestricted(_data);
        Assert.Equal(new[] { Path.Combine(_data, ".pin") }, Directory.GetFileSystemEntries(_data)); // never empty
        AssertRestricted(Path.Combine(_data, ".pin"));
    }

    [FactWhenElevated]
    public void Prepare_FolderAUserMadeFirst_IsSetAsideAsItIsAndMadeAnew()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, CurrentUser);
        WriteOwned("agent.pfx", CurrentUser);
        WriteOwned("agent.pfx.key", CurrentUser);
        WriteOwned(Path.Combine("update", "planted.exe"), Administrators); // in a user's folder nothing is used
        var before = Snapshot(_data);

        var setAside = Assert.Single(Prepare(_data));

        Assert.Equal(_data, setAside.From);
        Assert.Equal(_base, Path.GetDirectoryName(setAside.To));
        Assert.StartsWith("data.untrusted-", Path.GetFileName(setAside.To));
        Assert.Equal(before, Snapshot(setAside.To)); // contents, owners and access lists untouched
        Assert.Equal(new[] { Path.Combine(_data, ".pin") }, Directory.GetFileSystemEntries(_data));
        AssertRestricted(_data);
    }

    [FactWhenElevated]
    public void Prepare_FileWhereTheFolderShouldBe_IsSetAside()
    {
        File.WriteAllText(_data, "planted");

        var setAside = Assert.Single(Prepare(_data));

        Assert.Equal("planted", File.ReadAllText(setAside.To));
        AssertRestricted(_data);
    }

    [FactWhenElevated]
    public void Prepare_KeepsWhatSystemOrAdministratorsOwn_AndSetsTheRestAside()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string key = WriteOwned("agent.pfx.key", Administrators);
        string writable = WriteOwned("writable.txt", Administrators); // trusted owner, but not only its content
        Grant(writable, new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null));
        string pfx = WriteOwned("agent.pfx", LocalSystem);
        string log = WriteOwned(Path.Combine("logs", "agent.log"), Administrators);
        SetOwner(Path.Combine(_data, "logs"), Administrators);
        string planted = WriteOwned(Path.Combine("logs", "planted.txt"), CurrentUser);
        File.SetAttributes(planted, FileAttributes.ReadOnly);
        WriteOwned(Path.Combine("update", "Setup.exe"), Administrators);
        string update = Path.Combine(_data, "update");
        SetOwner(update, CurrentUser);
        var plantedBefore = Rules(planted);
        var updateBefore = Snapshot(update);

        var setAside = Prepare(_data);

        Assert.Equal(new[] { planted, update, writable }.Order(), setAside.Select(s => s.From).Order());
        Assert.False(File.Exists(planted));
        Assert.False(File.Exists(writable));
        Assert.False(Directory.Exists(update));
        // Out of the data folder altogether, so that the uninstaller, which deletes it, meets none of them
        Assert.All(setAside, s => Assert.Equal(_base, Path.GetDirectoryName(s.To)));
        Assert.All(setAside, s => Assert.StartsWith("data.untrusted-", Path.GetFileName(s.To)));
        string plantedNow = setAside.Single(s => s.From == planted).To;
        Assert.EndsWith("-planted.txt", plantedNow);
        Assert.Equal("planted.txt", File.ReadAllText(plantedNow));
        Assert.Equal(plantedBefore, Rules(plantedNow));
        Assert.Equal(updateBefore, Snapshot(setAside.Single(s => s.From == update).To));
        Assert.Equal("agent.pfx.key", File.ReadAllText(key));
        Assert.Equal("agent.pfx", File.ReadAllText(pfx));
        AssertRestricted(_data);
        AssertRestricted(Path.Combine(_data, "logs"));
        AssertRestricted(key);
        AssertRestricted(pfx);
        AssertRestricted(log);
    }

    [FactWhenElevated]
    public void Prepare_NextStart_HasNothingMoreToSetAside()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        WriteOwned("agent.pfx", CurrentUser);
        var first = Assert.Single(Prepare(_data));

        var second = Prepare(_data);

        Assert.Empty(second);
        Assert.Equal(_base, Path.GetDirectoryName(first.To));
        Assert.True(File.Exists(first.To));
        Assert.Equal(new[] { Path.Combine(_data, ".pin") }, Directory.GetFileSystemEntries(_data));
    }

    [FactWhenElevated]
    public void Prepare_EntryNamedLikeASetAsideOne_IsMovedOutLikeAnyOther()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string planted = WriteOwned("x.untrusted-1", CurrentUser);

        var setAside = Assert.Single(Prepare(_data));

        Assert.Equal(planted, setAside.From);
        Assert.False(File.Exists(planted));
    }

    [FactWhenElevated]
    public void Prepare_EntryWithAVeryLongName_IsStillSetAside()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        // Cut to length, this one would end in a dot
        string planted = WriteOwned(new string('n', 99) + "." + new string('m', 150), CurrentUser);

        var setAside = Assert.Single(Prepare(_data));

        Assert.Equal(planted, setAside.From);
        Assert.InRange(Path.GetFileName(setAside.To).Length, 1, 255);
        Assert.EndsWith("-" + new string('n', 99), setAside.To);
        Assert.True(File.Exists(setAside.To));
    }

    // ------------------------------------------------------------------ files others were allowed to write

    [TheoryWhenElevated]
    [InlineData("(A;;0x2;;;BU)")] // write
    [InlineData("(A;;0x4;;;BU)")] // append
    [InlineData("(A;;0x10;;;BU)")] // extended attributes
    [InlineData("(A;;0x100;;;BU)")] // attributes
    [InlineData("(A;;SD;;;BU)")] // delete
    [InlineData("(A;;WD;;;BU)")] // change the access list
    [InlineData("(A;;WO;;;BU)")] // take ownership
    [InlineData("(A;;GW;;;BU)")]
    [InlineData("(A;;GA;;;BU)")]
    [InlineData("(A;;FA;;;S-1-5-21-1-2-3-1001)")] // some account
    public void Prepare_FileOthersMayWrite_IsSetAside(string rule)
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string key = WriteOwned("agent.pfx.key", Administrators);
        SetAccess(key, "D:P(A;;FA;;;SY)(A;;FA;;;BA)" + rule);

        var setAside = Assert.Single(Prepare(_data));

        Assert.Equal(key, setAside.From);
    }

    [TheoryWhenElevated]
    [InlineData("(A;;0x1200a9;;;BU)")] // read and run
    [InlineData("(A;IO;FA;;;BU)")] // only for what would be inside, nothing of this file
    [InlineData("(D;;FA;;;BG)")] // a denial
    [InlineData("(A;;FA;;;S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464)")] // TrustedInstaller
    public void Prepare_FileOthersMayNotWrite_IsKept(string rule)
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string key = WriteOwned("agent.pfx.key", Administrators);
        SetAccess(key, "D:P(A;;FA;;;SY)(A;;FA;;;BA)" + rule);
        Assert.Contains(rule, RawRules(key)); // really there: otherwise this shows nothing

        Assert.Empty(Prepare(_data));

        AssertRestricted(key);
    }

    [FactWhenElevated]
    public void Prepare_FileWithoutAnAccessList_IsSetAside()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string key = WriteOwned("agent.pfx.key", Administrators);
        RemoveAccessList(key); // everyone may do everything

        var setAside = Assert.Single(Prepare(_data));

        Assert.Equal(key, setAside.From);
    }

    /// <summary>A normal installation: what SYSTEM made in a folder that had what %ProgramData% hands down.</summary>
    [FactWhenElevated]
    public void Prepare_FilesSystemMadeWithInheritedAccess_AreKept()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, LocalSystem);
        string key = WriteOwned("agent.pfx.key", LocalSystem);
        string pfx = WriteOwned("agent.pfx", LocalSystem);
        string log = WriteOwned(Path.Combine("logs", "agent.log"), LocalSystem);
        SetOwner(Path.Combine(_data, "logs"), LocalSystem);
        Assert.Contains("(A;ID;0x1200a9;;;BU)", Rules(key)); // Users may read it, and that is all
        Assert.DoesNotContain(CurrentUser.Value, Rules(key));

        Assert.Empty(Prepare(_data));

        AssertRestricted(key);
        AssertRestricted(pfx);
        AssertRestricted(log);
    }

    // ------------------------------------------------------------------ what appears while the folder is being dealt with

    [TheoryWhenElevated]
    [InlineData("Restricted", true)]
    [InlineData("Restricted", false)]
    [InlineData("Listed", true)] // after the listing: only the check of the pin itself sees it
    [InlineData("Listed", false)]
    public void Prepare_PinAUserSlipsIn_IsSetAsideAndMadeAnew(string stage, bool top)
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string folder = top ? _data : Path.Combine(_data, "update");
        Directory.CreateDirectory(folder);
        SetOwner(folder, Administrators);
        string pin = Path.Combine(folder, ".pin");
        bool planted = false;

        var setAside = Assert.Single(Prepare(_data, (s, path) =>
        {
            if (planted || s != Enum.Parse<PrepareStage>(stage) || path != folder) return;
            planted = true;
            File.WriteAllText(pin, "theirs");
            Own(pin, CurrentUser);
        }));

        Assert.True(planted);
        Assert.Equal(pin, setAside.From);
        Assert.Equal("theirs", File.ReadAllText(setAside.To));
        Assert.Equal("", File.ReadAllText(pin));
        AssertRestricted(pin);
    }

    [FactWhenElevated]
    public void Prepare_FileGivenASecondNameWhileItIsBeingKept_IsSetAside()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string pfx = WriteOwned("agent.pfx", Administrators);
        string other = Path.Combine(MakeOutsideFolder(), "other-name");
        bool linked = false;

        var setAside = Assert.Single(Prepare(_data, (stage, path) =>
        {
            if (linked || stage != PrepareStage.Restricted || path != pfx) return;
            linked = true;
            MakeLink("/H", other, pfx);
        }));

        Assert.True(linked);
        Assert.Equal(pfx, setAside.From);
        Assert.False(File.Exists(pfx));
    }

    /// <summary>
    /// Marked for deletion, an entry cannot be opened, and whoever marked it can take that back. An empty folder of
    /// theirs would then be left under its name, so it is not the same as gone.
    /// </summary>
    [TheoryWhenElevated]
    [InlineData("", true)] // the data folder itself
    [InlineData("update", true)]
    [InlineData("agent.pfx", false)]
    public void Prepare_EntryMarkedForDeletion_FailsTheStart(string name, bool isFolder)
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, name.Length == 0 ? CurrentUser : Administrators);
        string entry = name.Length == 0 ? _data : Path.Combine(_data, name);
        if (name.Length > 0)
        {
            if (isFolder) Directory.CreateDirectory(entry);
            else File.WriteAllText(entry, "theirs");
            if (isFolder) SetOwner(entry, CurrentUser);
            else Own(entry, CurrentUser);
        }

        using (var held = OpenForDeletion(entry))
        {
            MarkForDeletion(held, true);
            var ex = Assert.Throws<IOException>(() => Prepare(_data));
            Assert.Contains(entry, ex.Message);
            MarkForDeletion(held, false); // taken back: it is there again, as it was
        }

        Assert.True(Path.Exists(entry));
        Assert.Equal(entry, Assert.Single(Prepare(_data)).From); // and the next start can deal with it
    }

    [FactWhenElevated]
    public void Prepare_PathEndingInASeparator_DoesNotFollowALinkThere()
    {
        string outside = MakeOutsideFolder();
        var before = Snapshot(outside);
        MakeJunction(_data, outside);

        var setAside = Assert.Single(Prepare(_data + Path.DirectorySeparatorChar));

        Assert.Equal(_data, setAside.From);
        Assert.Equal(before, Snapshot(outside));
        Assert.False(File.GetAttributes(_data).HasFlag(FileAttributes.ReparsePoint));
        AssertRestricted(_data);
    }

    [Theory]
    [InlineData(@"B:\")]
    [InlineData(@"\\server\share")]
    public void Prepare_PathWithoutAFolderAboveIt_Throws(string path)
    {
        Assert.Throws<ArgumentException>(() => DataDirectorySecurity.Prepare(path));
        Assert.Null(DataDirectorySecurity.ReadTrusted(path, "agent.pfx"));
    }

    [FactWhenElevated]
    public void Prepare_LinkInside_IsSetAsideWithoutTouchingItsTarget()
    {
        string outside = MakeOutsideFolder();
        var before = Snapshot(outside);
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string link = Path.Combine(_data, "update");
        MakeJunction(link, outside);

        var setAside = Assert.Single(Prepare(_data));

        Assert.Equal(link, setAside.From);
        Assert.False(Directory.Exists(link));
        Assert.Equal(_base, Path.GetDirectoryName(setAside.To));
        Assert.True(File.GetAttributes(setAside.To).HasFlag(FileAttributes.ReparsePoint)); // the link itself moved
        Assert.Equal(before, Snapshot(outside));
    }

    [FactWhenElevated]
    public void Prepare_FolderThatIsALink_IsSetAsideAndReplacedByARealFolder()
    {
        string outside = MakeOutsideFolder();
        var before = Snapshot(outside);
        MakeJunction(_data, outside);

        var setAside = Assert.Single(Prepare(_data));

        Assert.True(File.GetAttributes(setAside.To).HasFlag(FileAttributes.ReparsePoint));
        Assert.False(File.GetAttributes(_data).HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(before, Snapshot(outside));
        AssertRestricted(_data);
    }

    [FactWhenElevated]
    public void Prepare_SecondNameOfAFileElsewhere_IsSetAsideAndTheFileKeepsItsAccessList()
    {
        string victim = Path.Combine(MakeOutsideFolder(), "victim.txt");
        Own(victim, Administrators);
        var before = Rules(victim);
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string link = Path.Combine(_data, "agent.pfx");
        MakeLink("/H", link, victim);

        var setAside = Assert.Single(Prepare(_data));

        Assert.Equal(link, setAside.From);
        Assert.Equal(before, Rules(victim));
    }

    [FactWhenElevated]
    public void Prepare_EntryThatShutsItsReaderOut_IsStillSetAside()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string planted = WriteOwned("agent.pfx", CurrentUser);
        ShutOut(planted);
        Assert.False(WithoutBackupPrivileges(() => CanReadSecurity(planted)));

        // Privileges that Prepare turned on for itself are off again once it is done
        var (setAside, readableAfterwards) = WithoutBackupPrivileges(() =>
        {
            var moved = Assert.Single(DataDirectorySecurity.Prepare(_data));
            return (moved, CanReadSecurity(moved.To));
        });

        Assert.Equal(planted, setAside.From);
        Assert.False(File.Exists(planted));
        Assert.False(readableAfterwards);
    }

    [FactWhenElevated]
    public void Prepare_UntrustedFolderThatShutsItsReaderOut_IsStillSetAside()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, CurrentUser);
        ShutOut(_data);
        Assert.False(WithoutBackupPrivileges(() => CanReadSecurity(_data)));

        var setAside = Assert.Single(Prepare(_data));

        Assert.Equal(_data, setAside.From);
        AssertRestricted(_data);
    }

    [FactWhenElevated]
    public void Prepare_UntrustedFolderThatCannotBeRenamed_FailsTheStartAndChangesNothing()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, CurrentUser);
        WriteOwned("agent.pfx", CurrentUser);
        var before = Snapshot(_data);

        using (OpenWithoutSharingDelete(_data))
        {
            var ex = Assert.Throws<IOException>(() => Prepare(_data));
            Assert.Contains(_data, ex.Message);
        }

        Assert.Equal(before, Snapshot(_data));
    }

    [FactWhenElevated]
    public void Prepare_UntrustedFileThatCannotBeRenamed_FailsTheStart()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string planted = WriteOwned("agent.pfx", CurrentUser);

        using var held = new FileStream(planted, FileMode.Open, FileAccess.Read, FileShare.Read);
        var ex = Assert.Throws<IOException>(() => Prepare(_data));

        Assert.Contains(planted, ex.Message);
    }

    /// <summary>The installer that restarts the service during an update holds its own file like this.</summary>
    [FactWhenElevated]
    public void Prepare_KeptFileInUseByARunningInstaller_DoesNotStopTheStart()
    {
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string setup = WriteOwned(Path.Combine("update", "Setup.exe"), Administrators);
        SetOwner(Path.Combine(_data, "update"), Administrators);

        using var running = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.Empty(Prepare(_data));
        AssertRestricted(setup);
    }

    /// <summary>The service goes on to use these paths; a handle from before the access list changed could still write.</summary>
    [FactWhenElevated]
    public void Prepare_EmptyFolderItKeeps_CanNoLongerBeTurnedIntoALinkInPlace()
    {
        string outside = MakeOutsideFolder();
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string update = Path.Combine(_data, "update");
        Directory.CreateDirectory(update);
        SetOwner(update, Administrators);

        Prepare(_data);

        Assert.False(LinkInPlace(update, outside));
        Assert.False(LinkInPlace(_data, outside));
    }

    // ------------------------------------------------------------------ an owner who swaps an entry midway

    public static TheoryData<bool, bool, string, bool> Swaps()
    {
        var data = new TheoryData<bool, bool, string, bool>();
        foreach (bool top in new[] { true, false })
        foreach (bool trusted in new[] { true, false })
        foreach (string stage in trusted ? new[] { "Classified", "Opened", "Restricted", "Listed" } : new[] { "Classified", "Opened" })
        foreach (bool inPlace in new[] { false, true })
            data.Add(top, trusted, stage, inPlace);
        return data;
    }

    [TheoryWhenElevated]
    [MemberData(nameof(Swaps))]
    public void Prepare_FolderSwappedForAJunctionMidway_LeavesWhatItPointsToAlone(bool top, bool trusted, string stage, bool inPlace)
    {
        var at = Enum.Parse<PrepareStage>(stage);
        string outside = MakeOutsideFolder();
        var before = Snapshot(outside);
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string entry = top ? _data : Path.Combine(_data, "update");
        Directory.CreateDirectory(entry); // empty, so that it can be turned into a junction in place
        SetOwner(entry, trusted ? Administrators : CurrentUser);
        bool reached = false, swapped = false;

        Prepare(_data, (s, path) =>
        {
            if (reached || s != at || path != entry) return;
            reached = true;
            swapped = inPlace ? LinkInPlace(entry, outside) : MoveAwayAndLink(entry, outside);
        });

        Assert.True(reached);
        // Once it is held open it cannot be moved away any more; an empty folder can still be changed in place
        Assert.Equal(inPlace || at == PrepareStage.Classified, swapped);
        Assert.Equal(before, Snapshot(outside));
        Assert.False(File.GetAttributes(_data).HasFlag(FileAttributes.ReparsePoint));
        AssertRestricted(_data);
        if (Directory.Exists(entry))
        {
            Assert.False(File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint));
            AssertRestricted(entry);
        }
    }

    [FactWhenElevated]
    public void Prepare_FileSwappedForASecondNameMidway_LeavesTheOtherFileAlone()
    {
        string victim = Path.Combine(MakeOutsideFolder(), "victim.txt");
        Own(victim, Administrators);
        var before = Rules(victim);
        Directory.CreateDirectory(_data);
        SetOwner(_data, Administrators);
        string entry = WriteOwned("agent.pfx", Administrators);
        bool swapped = false;

        Prepare(_data, (stage, path) =>
        {
            if (swapped || stage != PrepareStage.Classified || path != entry) return;
            swapped = true;
            File.Delete(entry);
            MakeLink("/H", entry, victim);
        });

        Assert.True(swapped);
        Assert.Equal(before, Rules(victim));
        Assert.False(File.Exists(entry));
    }

    // ------------------------------------------------------------------ reading the certificate (fingerprint command)

    [FactWhenElevated]
    public void TryLoadTrusted_CertificateOfTheService_IsRead()
    {
        using var made = MakeTrustedCertificate(_data);

        using var read = CertificateStore.TryLoadTrusted(_data, machineWide: false);

        Assert.Equal(made.Thumbprint, read?.Thumbprint);
    }

    [TheoryWhenElevated]
    [InlineData("")] // the folder
    [InlineData("agent.pfx")]
    [InlineData("agent.pfx.key")]
    public void TryLoadTrusted_AnythingAUserOwns_IsNotRead(string name)
    {
        MakeTrustedCertificate(_data).Dispose();
        if (name.Length == 0) SetOwner(_data, CurrentUser);
        else Own(Path.Combine(_data, name), CurrentUser);

        Assert.Null(CertificateStore.TryLoadTrusted(_data, machineWide: false));
    }

    [TheoryWhenElevated]
    [InlineData("agent.pfx")]
    [InlineData("agent.pfx.key")]
    public void TryLoadTrusted_FileOthersMayWrite_IsNotRead(string name)
    {
        MakeTrustedCertificate(_data).Dispose();
        Grant(Path.Combine(_data, name), new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null));

        Assert.Null(CertificateStore.TryLoadTrusted(_data, machineWide: false));
    }

    [FactWhenElevated]
    public void TryLoadTrusted_PathEndingInASeparator_DoesNotFollowALinkThere()
    {
        string elsewhere = Path.Combine(_base, "elsewhere");
        MakeTrustedCertificate(elsewhere).Dispose();
        MakeJunction(_data, elsewhere);

        Assert.Null(CertificateStore.TryLoadTrusted(_data + Path.DirectorySeparatorChar, machineWide: false));
    }

    [FactWhenElevated]
    public void TryLoadTrusted_ThroughALink_IsNotRead()
    {
        string elsewhere = Path.Combine(_base, "elsewhere");
        MakeTrustedCertificate(elsewhere).Dispose();
        MakeJunction(_data, elsewhere);

        Assert.Null(CertificateStore.TryLoadTrusted(_data, machineWide: false));
    }

    [FactWhenElevated]
    public void TryLoadTrusted_SecondNameOfAFileElsewhere_IsNotRead()
    {
        MakeTrustedCertificate(_data).Dispose();
        string pfx = Path.Combine(_data, "agent.pfx");
        MakeLink("/H", Path.Combine(_base, "other-name"), pfx);

        Assert.Null(CertificateStore.TryLoadTrusted(_data, machineWide: false));
    }

    [Fact]
    public void TryLoadTrusted_Missing_IsNull()
    {
        Assert.Null(CertificateStore.TryLoadTrusted(_data, machineWide: false));
    }

    // ------------------------------------------------------------------ helpers

    private System.Security.Cryptography.X509Certificates.X509Certificate2 MakeTrustedCertificate(string folder)
    {
        var certificate = CertificateStore.LoadOrCreate(folder, machineWide: false);
        SetOwner(folder, Administrators);
        Own(Path.Combine(folder, "agent.pfx"), Administrators);
        Own(Path.Combine(folder, "agent.pfx.key"), Administrators);
        return certificate;
    }

    private string WriteOwned(string name, SecurityIdentifier owner)
    {
        string path = Path.Combine(_data, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Path.GetFileName(name));
        Own(path, owner);
        return path;
    }

    private static void Own(string file, SecurityIdentifier owner)
    {
        var info = new FileInfo(file);
        var security = info.GetAccessControl();
        security.SetOwner(owner);
        info.SetAccessControl(security);
    }

    private static void SetOwner(string folder, SecurityIdentifier owner)
    {
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl();
        security.SetOwner(owner);
        info.SetAccessControl(security);
    }

    private static void Grant(string file, SecurityIdentifier account)
    {
        var info = new FileInfo(file);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.Modify, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    private static void SetAccess(string path, string sddl)
    {
        if (Directory.Exists(path))
        {
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
            new DirectoryInfo(path).SetAccessControl(security);
        }
        else
        {
            WriteAccessList(path, new RawSecurityDescriptor(sddl)); // the .NET classes drop rules that mean nothing on a file
        }
    }

    private static void RemoveAccessList(string file) => WriteAccessList(file,
        new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent | ControlFlags.SelfRelative, null, null, null, null));

    private static void WriteAccessList(string file, RawSecurityDescriptor security)
    {
        var bytes = new byte[security.BinaryLength];
        security.GetBinaryForm(bytes, 0);
        Assert.True(SetFileSecurityW(file, 0x00000004 /* DACL */, bytes));
    }

    /// <summary>The access list as it is stored.</summary>
    private static string RawRules(string file)
    {
        using var parent = FileHandles.OpenFolderByPath(Path.GetDirectoryName(file)!);
        using var handle = FileHandles.TryOpen(parent, Path.GetFileName(file), FileHandles.ReadControl, file);
        return FileHandles.SecurityOf(handle!, file).GetSddlForm(AccessControlSections.Access);
    }

    private static SafeFileHandle OpenForDeletion(string path)
    {
        var handle = CreateFileW(path, 0x00110000 /* DELETE, synchronize */, 7, IntPtr.Zero, 3,
            0x02200000 /* backup semantics, the link itself */, IntPtr.Zero);
        Assert.False(handle.IsInvalid);
        return handle;
    }

    private static void MarkForDeletion(SafeFileHandle handle, bool delete)
    {
        int mark = delete ? 1 : 0;
        Assert.True(SetFileInformationByHandle(handle, 4 /* FileDispositionInfo */, ref mark, 1));
    }

    /// <summary>Leaves even the owner unable to read the access list, short of a backup privilege.</summary>
    private static void ShutOut(string path)
    {
        var ownerRights = new SecurityIdentifier("S-1-3-4"); // takes the place of what an owner may always do
        if (Directory.Exists(path))
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(ownerRights, FileSystemRights.Synchronize, AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(security);
        }
        else
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(ownerRights, FileSystemRights.Synchronize, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
    }

    /// <summary>
    /// Runs on a copy of the token with the backup privileges off. A shell (Git Bash) can hand the tests a token with
    /// them on, which would let anything be opened and prove nothing about the service.
    /// </summary>
    private static T WithoutBackupPrivileges<T>(Func<T> action)
    {
        Assert.True(ImpersonateSelf(2 /* SecurityImpersonation */));
        try
        {
            Assert.True(OpenThreadToken(GetCurrentThread(), 0x0028 /* adjust privileges, query */, true, out var token));
            using (token)
            {
                string[] names = ["SeBackupPrivilege", "SeRestorePrivilege", "SeTakeOwnershipPrivilege"];
                var off = new byte[4 + names.Length * 12]; // TOKEN_PRIVILEGES with no attributes set
                BitConverter.GetBytes(names.Length).CopyTo(off, 0);
                for (int i = 0; i < names.Length; i++)
                {
                    Assert.True(LookupPrivilegeValue(null, names[i], out long luid));
                    BitConverter.GetBytes(luid).CopyTo(off, 4 + i * 12);
                }
                Assert.True(AdjustTokenPrivileges(token, false, off, 0, IntPtr.Zero, IntPtr.Zero));
            }
            return action();
        }
        finally
        {
            RevertToSelf();
        }
    }

    /// <summary>Whether the entry can be opened to read its owner with what this thread has on.</summary>
    private static bool CanReadSecurity(string path)
    {
        using var handle = CreateFileW(path, 0x00020000 /* READ_CONTROL */, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        return !handle.IsInvalid;
    }

    private static string Rules(string path)
    {
        FileSystemSecurity security = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl()
            : new FileInfo(path).GetAccessControl();
        return security.GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner);
    }

    /// <summary>Names, contents, owners and access lists of a folder and everything in it.</summary>
    private static string Snapshot(string folder)
    {
        var text = new StringBuilder(Rules(folder));
        foreach (string entry in Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Order())
        {
            text.Append('\n').Append(Path.GetRelativePath(folder, entry)).Append(' ').Append(Rules(entry));
            if (File.Exists(entry)) text.Append(' ').Append(File.ReadAllText(entry));
        }
        return text.ToString();
    }

    private static void AssertRestricted(string path)
    {
        FileSystemSecurity security = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl()
            : new FileInfo(path).GetAccessControl();
        Assert.Equal(Administrators, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(security.AreAccessRulesProtected);
        var accounts = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Select(r => r.IdentityReference.Value).Distinct().Order();
        Assert.Equal(new[] { LocalSystem.Value, Administrators.Value }.Order(), accounts);
    }

    private string MakeOutsideFolder()
    {
        string outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "victim.txt"), "keep");
        return outside;
    }

    /// <summary>A junction needs no privilege, so any user can leave one.</summary>
    private static void MakeJunction(string link, string target) => MakeLink("/J", link, target);

    private static void MakeLink(string kind, string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink {kind} \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private static bool MoveAwayAndLink(string folder, string target)
    {
        try { Directory.Move(folder, folder + "-moved"); }
        catch (IOException) { return false; }
        MakeJunction(folder, target);
        return true;
    }

    /// <summary>Turns an empty folder into a junction without renaming or deleting it (FSCTL_SET_REPARSE_POINT).</summary>
    private static bool LinkInPlace(string folder, string target)
    {
        byte[] substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        byte[] print = Encoding.Unicode.GetBytes(target);
        var buffer = new MemoryStream();
        var writer = new BinaryWriter(buffer);
        writer.Write(0xA0000003u); // IO_REPARSE_TAG_MOUNT_POINT
        writer.Write((ushort)(8 + substitute.Length + 2 + print.Length + 2));
        writer.Write((ushort)0);
        writer.Write((ushort)0);
        writer.Write((ushort)substitute.Length);
        writer.Write((ushort)(substitute.Length + 2));
        writer.Write((ushort)print.Length);
        writer.Write(substitute);
        writer.Write((ushort)0);
        writer.Write(print);
        writer.Write((ushort)0);

        using var handle = CreateFileW(folder, 0x40000000 /* GENERIC_WRITE */, 7, IntPtr.Zero, 3 /* OPEN_EXISTING */,
            0x02200000 /* backup semantics, the link itself */, IntPtr.Zero);
        Assert.False(handle.IsInvalid);
        byte[] input = buffer.ToArray();
        return DeviceIoControl(handle, 0x000900A4, input, input.Length, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    private static SafeFileHandle OpenWithoutSharingDelete(string folder)
    {
        var handle = CreateFileW(folder, 0x80000000 /* GENERIC_READ */, 3 /* read, write */, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        Assert.False(handle.IsInvalid);
        return handle;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ImpersonateSelf(int level);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool RevertToSelf();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenThreadToken(IntPtr thread, uint access, bool openAsSelf, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll, byte[] state, int length,
        IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetFileSecurityW(string name, uint information, byte[] descriptor);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref int information, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, IntPtr output, int outputSize,
        out int returned, IntPtr overlapped);
}

/// <summary>A fact that makes Administrators the owner of files, which takes an elevated process.</summary>
public sealed class FactWhenElevatedAttribute : FactAttribute
{
    public FactWhenElevatedAttribute() => Skip = Elevation.SkipReason;
}

/// <summary>The same for a theory.</summary>
public sealed class TheoryWhenElevatedAttribute : TheoryAttribute
{
    public TheoryWhenElevatedAttribute() => Skip = Elevation.SkipReason;
}

internal static class Elevation
{
    public static string? SkipReason
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ? null : "Needs an elevated process.";
        }
    }
}
