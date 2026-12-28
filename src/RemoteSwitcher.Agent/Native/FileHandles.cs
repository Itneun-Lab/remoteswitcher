using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RemoteSwitcher.Agent.Native;

/// <summary>
/// Files and folders as handles. An entry is opened relative to its folder's handle and a link is opened itself, so
/// whatever a user does to the names in between, nothing here is led anywhere else. Failures are <see cref="IOException"/>s.
/// </summary>
internal static class FileHandles
{
    public const uint ListDirectory = 0x0001;
    public const uint ReadData = ListDirectory; // the same right, on a file
    public const uint Delete = 0x00010000; // renaming
    public const uint ReadControl = 0x00020000;
    public const uint WriteDac = 0x00040000;
    public const uint WriteOwner = 0x00080000;
    private const uint Traverse = 0x0020;
    private const uint ReadAttributes = 0x0080;
    private const uint Synchronize = 0x00100000;

    private const uint OwnerInformation = 0x00000001;
    private const uint DaclInformation = 0x00000004;
    private const uint ProtectedDaclInformation = 0x80000000;

    private const int DeletePendingLooks = 10;
    private const int DeletePendingPauseMs = 20;

    /// <summary>A folder by its path: only for one that no user can rename or replace.</summary>
    public static SafeFileHandle OpenFolderByPath(string path)
    {
        var handle = AgentNative.CreateFile(path, Traverse | ReadAttributes | Synchronize, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, 3 /* OPEN_EXISTING */, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw Failed("Could not open", path, error);
    }

    /// <summary>
    /// Null when there is no such entry, or when the folder has itself become a link. An entry that is marked for
    /// deletion is an error, not a missing one: it stays if the mark is taken back. The share mode only binds others while
    /// the handle may read, write or delete.
    /// </summary>
    public static SafeFileHandle? TryOpen(SafeFileHandle folder, string name, uint access, string path,
        FileShare share = FileShare.ReadWrite | FileShare.Delete)
    {
        int status = NtOpen(folder, name, access, share, AgentNative.FILE_OPEN, 0, null, out SafeFileHandle handle);
        if (status >= 0) return handle;
        handle.Dispose();
        if (status is AgentNative.STATUS_OBJECT_NAME_NOT_FOUND or AgentNative.STATUS_OBJECT_PATH_NOT_FOUND
            or AgentNative.STATUS_REPARSE_POINT_NOT_RESOLVED) return null;
        throw FailedStatus("Could not open", path, status);
    }

    /// <summary>A folder born with that security descriptor. Does nothing when the name is taken.</summary>
    public static void TryCreateFolder(SafeFileHandle parent, string name, byte[] security, string path)
    {
        int status = NtOpen(parent, name, ListDirectory, FileShare.ReadWrite, AgentNative.FILE_CREATE,
            AgentNative.FILE_DIRECTORY_FILE, security, out SafeFileHandle handle);
        handle.Dispose();
        if (status < 0 && status != AgentNative.STATUS_OBJECT_NAME_COLLISION) throw FailedStatus("Could not create", path, status);
    }

    /// <summary>
    /// Opens the entry to look at its security, as a new file with that security descriptor when there is none. What is
    /// there already stays as it is, whatever it is. Null when the folder has itself become a link.
    /// </summary>
    public static SafeFileHandle? TryOpenOrCreate(SafeFileHandle folder, string name, byte[] security, string path)
    {
        int status = NtOpen(folder, name, ReadControl, FileShare.ReadWrite | FileShare.Delete, AgentNative.FILE_OPEN_IF,
            0, security, out SafeFileHandle handle);
        if (status >= 0) return handle;
        handle.Dispose();
        if (status == AgentNative.STATUS_REPARSE_POINT_NOT_RESOLVED) return null;
        throw FailedStatus("Could not create", path, status);
    }

    public static (FileAttributes Attributes, uint Links) Inspect(SafeFileHandle handle, string path)
    {
        if (!AgentNative.GetFileInformationByHandle(handle, out var information))
            throw Failed("Could not look at", path, Marshal.GetLastWin32Error());
        return ((FileAttributes)information.FileAttributes, information.NumberOfLinks);
    }

    /// <summary>Owner and access list of the entry, read together.</summary>
    public static RawSecurityDescriptor SecurityOf(SafeFileHandle handle, string path)
    {
        const uint wanted = OwnerInformation | DaclInformation;
        AgentNative.GetKernelObjectSecurity(handle, wanted, null, 0, out int length);
        var descriptor = new byte[length];
        if (length == 0 || !AgentNative.GetKernelObjectSecurity(handle, wanted, descriptor, length, out _))
            throw Failed("Could not read the security of", path, Marshal.GetLastWin32Error());
        return new RawSecurityDescriptor(descriptor, 0);
    }

    /// <summary>Sets owner and protected access list of this one entry; nothing is passed on to what is in it.</summary>
    public static void SetSecurity(SafeFileHandle handle, byte[] descriptor, string path)
    {
        if (!AgentNative.SetKernelObjectSecurity(handle, OwnerInformation | DaclInformation | ProtectedDaclInformation, descriptor))
            throw Failed("Could not restrict", path, Marshal.GetLastWin32Error());
    }

    /// <summary>What is in the folder the handle was opened on, which needs <see cref="ListDirectory"/>.</summary>
    public static List<string> Names(SafeFileHandle folder, string path)
    {
        const int ErrorNoMoreFiles = 18, NameLengthAt = 60, NameAt = 104;
        var names = new List<string>();
        var buffer = new byte[64 * 1024];
        int informationClass = AgentNative.FileIdBothDirectoryRestartInfo;
        while (AgentNative.GetFileInformationByHandleEx(folder, informationClass, buffer, buffer.Length))
        {
            informationClass = AgentNative.FileIdBothDirectoryInfo;
            int entry = 0, next;
            do
            {
                next = BitConverter.ToInt32(buffer, entry);
                string name = Encoding.Unicode.GetString(buffer, entry + NameAt, BitConverter.ToInt32(buffer, entry + NameLengthAt));
                if (name is not ("." or "..")) names.Add(name);
                entry += next;
            }
            while (next != 0);
        }
        int error = Marshal.GetLastWin32Error();
        if (error != ErrorNoMoreFiles) throw Failed("Could not list", path, error);
        return names;
    }

    /// <summary>
    /// Moves what the handle (opened for <see cref="Delete"/>) refers to, as it is, into <paramref name="folder"/> under
    /// a new name. A link moves itself. Both must be on the same volume.
    /// </summary>
    public static void Rename(SafeFileHandle handle, SafeFileHandle folder, string newName, string path)
    {
        // FILE_RENAME_INFORMATION: ReplaceIfExists stays zero, then RootDirectory, the length and the bare name
        byte[] name = Encoding.Unicode.GetBytes(newName);
        int nameAt = IntPtr.Size * 2 + sizeof(int);
        var information = new byte[Math.Max(nameAt + name.Length + 2, IntPtr.Size * 3)];
        IntPtr root = folder.DangerousGetHandle();
        byte[] rootBytes = IntPtr.Size == 8 ? BitConverter.GetBytes(root.ToInt64()) : BitConverter.GetBytes(root.ToInt32());
        rootBytes.CopyTo(information, IntPtr.Size);
        BitConverter.GetBytes(name.Length).CopyTo(information, IntPtr.Size * 2);
        name.CopyTo(information, nameAt);

        var pinned = GCHandle.Alloc(information, GCHandleType.Pinned);
        try
        {
            int status = AgentNative.NtSetInformationFile(handle, out _, pinned.AddrOfPinnedObject(), information.Length,
                AgentNative.FileRenameInformation);
            if (status < 0) throw FailedStatus("Could not rename", path, status);
        }
        finally
        {
            GC.KeepAlive(folder);
            pinned.Free();
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> with the backup and restore privileges on for this thread only, so that no access
    /// list a user wrote keeps an entry from being looked at or renamed. SYSTEM has both, but not on.
    /// </summary>
    public static void WithBackupPrivileges(Action action)
    {
        SafeAccessTokenHandle? token = ThreadToken();
        bool impersonating = token == null;
        if (impersonating && !AgentNative.ImpersonateSelf(AgentNative.SecurityImpersonation))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "ImpersonateSelf");
        try
        {
            token ??= ThreadToken() ?? throw new Win32Exception(AgentNative.ERROR_NO_TOKEN, "OpenThreadToken");
            byte[] enable = PrivilegeState("SeBackupPrivilege", "SeRestorePrivilege");
            var previous = new byte[enable.Length];
            if (!AgentNative.AdjustTokenPrivileges(token, false, enable, previous.Length, previous, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "AdjustTokenPrivileges");
            try
            {
                action();
            }
            finally
            {
                AgentNative.AdjustTokenPrivileges(token, false, previous, 0, null, out _);
            }
        }
        finally
        {
            token?.Dispose();
            if (impersonating) AgentNative.RevertToSelf();
        }
    }

    /// <summary>Null when the thread has no token of its own.</summary>
    private static SafeAccessTokenHandle? ThreadToken()
    {
        if (AgentNative.OpenThreadToken(AgentNative.GetCurrentThread(),
                AgentNative.TOKEN_ADJUST_PRIVILEGES | AgentNative.TOKEN_QUERY, true, out SafeAccessTokenHandle token)) return token;
        int error = Marshal.GetLastWin32Error();
        token.Dispose();
        return error == AgentNative.ERROR_NO_TOKEN ? null : throw new Win32Exception(error, "OpenThreadToken");
    }

    private static byte[] PrivilegeState(params string[] names)
    {
        var state = new byte[sizeof(int) + names.Length * (sizeof(long) + sizeof(int))];
        BitConverter.GetBytes(names.Length).CopyTo(state, 0);
        for (int i = 0; i < names.Length; i++)
        {
            if (!AgentNative.LookupPrivilegeValue(null, names[i], out long luid))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "LookupPrivilegeValue");
            int at = sizeof(int) + i * (sizeof(long) + sizeof(int));
            BitConverter.GetBytes(luid).CopyTo(state, at);
            BitConverter.GetBytes(AgentNative.SE_PRIVILEGE_ENABLED).CopyTo(state, at + sizeof(long));
        }
        return state;
    }

    private static int NtOpen(SafeFileHandle folder, string name, uint access, FileShare share, uint disposition,
        uint options, byte[]? security, out SafeFileHandle handle)
    {
        IntPtr text = Marshal.StringToHGlobalUni(name);
        IntPtr objectName = Marshal.AllocHGlobal(Marshal.SizeOf<AgentNative.UNICODE_STRING>());
        var pinned = security == null ? default : GCHandle.Alloc(security, GCHandleType.Pinned);
        try
        {
            ushort length = checked((ushort)(name.Length * 2));
            Marshal.StructureToPtr(new AgentNative.UNICODE_STRING { Length = length, MaximumLength = length, Buffer = text }, objectName, false);
            var attributes = new AgentNative.OBJECT_ATTRIBUTES
            {
                Length = Marshal.SizeOf<AgentNative.OBJECT_ATTRIBUTES>(),
                RootDirectory = folder.DangerousGetHandle(),
                ObjectName = objectName,
                Attributes = AgentNative.OBJ_CASE_INSENSITIVE,
                SecurityDescriptor = security == null ? IntPtr.Zero : pinned.AddrOfPinnedObject(),
            };
            // Marked for deletion and not gone yet: whoever holds it can still take that back. Looked at again for a
            // moment (the service is starting), then reported as it is
            for (int look = 1; ; look++)
            {
                int status = AgentNative.NtCreateFile(out handle, access | ReadAttributes | Synchronize, attributes, out _,
                    IntPtr.Zero, (uint)FileAttributes.Normal, (uint)share, disposition,
                    options | AgentNative.FILE_OPEN_REPARSE_POINT | AgentNative.FILE_OPEN_FOR_BACKUP_INTENT | AgentNative.FILE_SYNCHRONOUS_IO_NONALERT,
                    IntPtr.Zero, 0);
                if (status != AgentNative.STATUS_DELETE_PENDING || look == DeletePendingLooks) return status;
                handle.Dispose();
                Thread.Sleep(DeletePendingPauseMs);
            }
        }
        finally
        {
            GC.KeepAlive(folder);
            if (pinned.IsAllocated) pinned.Free();
            Marshal.FreeHGlobal(objectName);
            Marshal.FreeHGlobal(text);
        }
    }

    private static IOException FailedStatus(string what, string path, int status) =>
        status == AgentNative.STATUS_DELETE_PENDING // otherwise reported as access denied
            ? new IOException($"{what} '{path}': it is marked for deletion and still open elsewhere.")
            : Failed(what, path, AgentNative.RtlNtStatusToDosError(status));

    private static IOException Failed(string what, string path, int error) =>
        new($"{what} '{path}': {new Win32Exception(error).Message} (error {error})");
}
