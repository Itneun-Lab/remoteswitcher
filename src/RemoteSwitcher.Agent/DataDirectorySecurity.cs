using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using RemoteSwitcher.Agent.Native;

namespace RemoteSwitcher.Agent;

/// <summary>An entry of the data folder that was moved out of the way.</summary>
internal sealed record SetAside(string From, string To);

/// <summary>Points of <see cref="DataDirectorySecurity.Prepare"/> at which tests step in, as an owner would.</summary>
internal enum PrepareStage
{
    /// <summary>An entry was looked at and is about to be opened for what is done with it.</summary>
    Classified,

    /// <summary>It is open and was looked at again; it is about to be changed.</summary>
    Opened,

    /// <summary>It has its new access list: a folder is about to be listed, a file to be looked at once more.</summary>
    Restricted,

    /// <summary>What is in a folder has been dealt with; its pin file is about to be made sure of.</summary>
    Listed,
}

/// <summary>
/// The service's data folder holds its TLS key and the installers it runs as SYSTEM, but any local user may create
/// folders and files in %ProgramData%, before the agent is installed or after it was removed. What SYSTEM,
/// Administrators or TrustedInstaller do not own, every link, and every file that others were allowed to write is moved
/// out of the data folder, to %ProgramData% under a new name: never gone into, deleted or given another access list.
/// None of it stays in the data folder, which the uninstaller deletes with everything in it.
/// <para>
/// An owner can swap an entry at any moment, so nothing is decided about a name and then done to the name: every entry
/// is opened relative to its folder's handle without following links, and what is changed is checked on that handle.
/// </para>
/// </summary>
internal static class DataDirectorySecurity
{
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const string AsideMark = ".untrusted-";
    private const string PinName = ".pin";
    private const int Attempts = 5; // several looks: a user can put something back between two steps

    /// <summary>The rights that change a file, its name, or who may do so.</summary>
    private const int WriteRights = 0x0002 /* write */ | 0x0004 /* append */ | 0x0010 /* extended attributes */
        | 0x0100 /* attributes */ | 0x00010000 /* delete */ | 0x00040000 /* access list */ | 0x00080000 /* owner */
        | 0x10000000 /* generic all */ | 0x40000000 /* generic write */;

    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private static readonly byte[] FolderDescriptor =
        Restricted(new DirectorySecurity(), InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);

    private static readonly byte[] FileDescriptor = Restricted(new FileSecurity(), InheritanceFlags.None);

    private readonly record struct Found(bool IsFolder, bool IsTrusted);

    public static bool IsTrustedAccount(SecurityIdentifier? account) =>
        account != null && (account == LocalSystem || account == Administrators || account.Value == TrustedInstallerSid);

    /// <summary>
    /// Makes <paramref name="path"/> a real folder that only SYSTEM and Administrators own or can use. Returns what
    /// had to be set aside. Throws when that cannot be reached: nothing in the folder may be used then.
    /// </summary>
    public static IReadOnlyList<SetAside> Prepare(string path, Action<PrepareStage, string>? between = null)
    {
        var at = Split(path) ?? throw new ArgumentException($"'{path}' is not a folder inside another one.", nameof(path));
        var aside = new List<SetAside>();
        try
        {
            FileHandles.WithBackupPrivileges(() =>
            {
                // %ProgramData% itself, which users cannot rename. What is set aside goes here too
                using var outside = FileHandles.OpenFolderByPath(at.Parent);
                new Pass(outside, at.Parent, at.Name, aside, between).Folder();
            });
        }
        catch (IOException ex) when (aside.Count > 0)
        {
            throw new IOException($"{ex.Message} Already set aside: {string.Join(", ", aside.Select(a => a.To))}", ex);
        }
        return aside;
    }

    /// <summary>
    /// The content of a file in the data folder, when SYSTEM or Administrators own folder and file, neither is a link
    /// and nobody else may write the file. Null otherwise, and when it may not be read. Changes nothing.
    /// </summary>
    public static byte[]? ReadTrusted(string folder, string name)
    {
        if (Split(folder) is not { } at) return null;
        try
        {
            using var parent = FileHandles.OpenFolderByPath(at.Parent);
            using var data = FileHandles.TryOpen(parent, at.Name, FileHandles.ReadControl, folder);
            if (data == null || Classify(data, folder) is not { IsTrusted: true, IsFolder: true }) return null;

            string path = Path.Combine(folder, name);
            using var file = FileHandles.TryOpen(data, name, FileHandles.ReadControl | FileHandles.ReadData, path);
            if (file == null || Classify(file, path) is not { IsTrusted: true, IsFolder: false }) return null;

            using var stream = new FileStream(file, FileAccess.Read);
            var content = new MemoryStream();
            stream.CopyTo(content);
            return content.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The folder <paramref name="path"/> is in and its name there; null for a path without the two. A separator at the
    /// end is dropped: the name would be empty, and a link would be followed on the way to it.
    /// </summary>
    private static (string Parent, string Name)? Split(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string? parent = Path.GetDirectoryName(path);
        string name = Path.GetFileName(path);
        return parent == null || name.Length == 0 ? null : (parent, name);
    }

    /// <summary>
    /// A link, or a file that also has a name somewhere else, is never trusted. Nor is a file that others were allowed
    /// to write: what is in it may be theirs already, and a handle they hold open keeps that access. A folder is not
    /// asked this, as one made by an older version still has what %ProgramData% hands down.
    /// </summary>
    private static Found Classify(SafeFileHandle handle, string path)
    {
        var (attributes, links) = FileHandles.Inspect(handle, path);
        bool folder = attributes.HasFlag(FileAttributes.Directory);
        bool link = attributes.HasFlag(FileAttributes.ReparsePoint) || (!folder && links > 1);
        var security = FileHandles.SecurityOf(handle, path);
        bool trusted = !link && IsTrustedAccount(security.Owner) && (folder || !OthersMayWrite(security.DiscretionaryAcl));
        return new Found(folder, trusted);
    }

    private static bool OthersMayWrite(RawAcl? rules)
    {
        if (rules == null) return true; // no access list at all: everyone may do everything
        foreach (GenericAce rule in rules)
        {
            if (rule.AceFlags.HasFlag(AceFlags.InheritOnly)) continue; // says nothing about this entry
            if (rule is not QualifiedAce known) return true; // of a kind that cannot be read: not taken to be harmless
            if (known.AceQualifier == AceQualifier.AccessAllowed && (known.AccessMask & WriteRights) != 0
                && !IsTrustedAccount(known.SecurityIdentifier)) return true;
        }
        return false;
    }

    private static byte[] Restricted(FileSystemSecurity security, InheritanceFlags inherit)
    {
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in new[] { LocalSystem, Administrators })
        {
            security.AddAccessRule((FileSystemAccessRule)security.AccessRuleFactory(account, (int)FileSystemRights.FullControl,
                false, inherit, PropagationFlags.None, AccessControlType.Allow));
        }
        return security.GetSecurityDescriptorBinaryForm();
    }

    /// <summary>One run of <see cref="Prepare"/> over the folder <paramref name="dataName"/> in <paramref name="outside"/>.</summary>
    private sealed class Pass(SafeFileHandle outside, string outsidePath, string dataName, List<SetAside> aside,
        Action<PrepareStage, string>? between)
    {
        public void Folder()
        {
            string path = Path.Combine(outsidePath, dataName);
            for (int attempt = 0; attempt < Attempts; attempt++)
            {
                if (Look(outside, dataName, path) is not { } found)
                {
                    FileHandles.TryCreateFolder(outside, dataName, FolderDescriptor, path); // born with the right owner and access list
                }
                else if (found is { IsTrusted: true, IsFolder: true })
                {
                    if (KeepFolder(outside, dataName, path)) return;
                }
                else
                {
                    Move(outside, dataName, path, isDataFolder: true);
                }
            }
            throw new IOException($"Could not make '{path}' a folder owned by SYSTEM or Administrators.");
        }

        private void Entry(SafeFileHandle folder, string folderPath, string name)
        {
            string path = Path.Combine(folderPath, name);
            for (int attempt = 0; attempt < Attempts; attempt++)
            {
                if (Look(folder, name, path) is not { } found) return;
                if (found.IsTrusted)
                {
                    if (found.IsFolder ? KeepFolder(folder, name, path) : KeepFile(folder, name, path)) return;
                }
                else
                {
                    Move(folder, name, path, isDataFolder: false);
                }
            }
            throw new IOException($"Could not make '{path}' safe: it keeps changing.");
        }

        /// <summary>Asks for no access to the contents, so that nothing a user holds open is in the way.</summary>
        private Found? Look(SafeFileHandle folder, string name, string path)
        {
            Found found;
            using (var handle = FileHandles.TryOpen(folder, name, FileHandles.ReadControl, path))
            {
                if (handle == null) return null;
                found = Classify(handle, path);
            }
            between?.Invoke(PrepareStage.Classified, path);
            return found;
        }

        /// <summary>False when it is not a trusted folder (any more): to be looked at again.</summary>
        private bool KeepFolder(SafeFileHandle parent, string name, string path)
        {
            // Not shared for delete: while it is held, it cannot be renamed or replaced
            using var handle = FileHandles.TryOpen(parent, name,
                FileHandles.ListDirectory | FileHandles.ReadControl | FileHandles.WriteDac | FileHandles.WriteOwner,
                path, FileShare.ReadWrite);
            if (handle == null || Classify(handle, path) is not { IsTrusted: true, IsFolder: true }) return false;
            between?.Invoke(PrepareStage.Opened, path);

            FileHandles.SetSecurity(handle, FolderDescriptor, path); // first, so that nothing more can be added
            between?.Invoke(PrepareStage.Restricted, path);
            foreach (string entry in FileHandles.Names(handle, path)) Entry(handle, path, entry);
            between?.Invoke(PrepareStage.Listed, path);

            // Never left empty: an empty folder can be turned into a link in place, through a handle that was opened
            // before the access list changed, and the service goes on to use these paths
            string pinPath = Path.Combine(path, PinName);
            using (var pin = FileHandles.TryOpenOrCreate(handle, PinName, FileDescriptor, pinPath))
            {
                // It may be somebody else's, put there after the listing: then the next look sets it aside
                if (pin == null || Classify(pin, pinPath) is not { IsTrusted: true, IsFolder: false }) return false;
            }
            return Classify(handle, path).IsTrusted;
        }

        /// <summary>False when it is not a trusted file (any more): to be looked at again.</summary>
        private bool KeepFile(SafeFileHandle folder, string name, string path)
        {
            // No access to the data: the installer that restarts the service holds its own file and is not in the way
            using var handle = FileHandles.TryOpen(folder, name,
                FileHandles.ReadControl | FileHandles.WriteDac | FileHandles.WriteOwner, path);
            if (handle == null || Classify(handle, path) is not { IsTrusted: true, IsFolder: false }) return false;
            between?.Invoke(PrepareStage.Opened, path);

            FileHandles.SetSecurity(handle, FileDescriptor, path);
            between?.Invoke(PrepareStage.Restricted, path);
            return Classify(handle, path).IsTrusted; // it may have been given a second name meanwhile
        }

        /// <summary>
        /// Moves a link itself, or a folder with everything in it, as it is, to %ProgramData% under a new name. Throws
        /// when it cannot.
        /// </summary>
        private void Move(SafeFileHandle folder, string name, string path, bool isDataFolder)
        {
            using var handle = FileHandles.TryOpen(folder, name, FileHandles.Delete | FileHandles.ReadControl, path, FileShare.ReadWrite);
            if (handle == null) return;
            var found = Classify(handle, path);
            if (found.IsTrusted && (found.IsFolder || !isDataFolder)) return; // something else by now: looked at again
            between?.Invoke(PrepareStage.Opened, path);

            string newName = $"{dataName}{AsideMark}{DateTime.UtcNow:yyyyMMddHHmmss}-{RandomNumberGenerator.GetHexString(8)}";
            // What it was called, as far as it fits. A name ending in a dot or a space is awkward to delete later
            if (!isDataFolder) newName += "-" + name[..Math.Min(name.Length, 100)].TrimEnd(' ', '.');
            FileHandles.Rename(handle, outside, newName, path);
            aside.Add(new SetAside(path, Path.Combine(outsidePath, newName)));
        }
    }
}
