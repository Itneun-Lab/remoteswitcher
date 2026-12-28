using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace RemoteSwitcher.Native.Security;

/// <summary>What the Windows Security prompt returned and how Windows judged it.</summary>
/// <param name="Error">0 = LogonUser accepted it; otherwise LogonUser's (or the prompt's) Win32 error.</param>
public readonly record struct PasswordAttempt(bool Canceled, int Error, bool PasswordWasEmpty, bool IsCurrentUser, string ErrorText);

/// <summary>
/// The Windows Security user name + password prompt, checked with LogonUser. Generic mode returns plain text,
/// so PIN or fingerprint tiles (which LogonUser cannot check) never appear. The password lives only in char
/// arrays that are zeroed after use.
/// </summary>
public static class CredentialPrompt
{
    private const int CREDUIWIN_GENERIC = 0x1;
    private const int CRED_PACK_GENERIC_CREDENTIALS = 0x4;
    private const int ERROR_CANCELLED = 1223;
    private const int LOGON32_LOGON_INTERACTIVE = 2, LOGON32_PROVIDER_DEFAULT = 0;
    private const int MaxUserName = 514, MaxDomain = 338, MaxPassword = 257; // CREDUI_MAX_* + 1

    /// <summary>Shows the prompt over <paramref name="owner"/>, pre-filled with the signed-in user, and tries the password.</summary>
    public static PasswordAttempt Ask(IntPtr owner, string caption, string message)
    {
        IntPtr inBuffer = IntPtr.Zero, outBuffer = IntPtr.Zero;
        uint outSize = 0;
        char[] user = new char[MaxUserName], domain = new char[MaxDomain], password = new char[MaxPassword];
        try
        {
            using (var me = WindowsIdentity.GetCurrent())
            {
                int inSize = 0;
                CredPackAuthenticationBuffer(CRED_PACK_GENERIC_CREDENTIALS, me.Name, "", IntPtr.Zero, ref inSize);
                inBuffer = Marshal.AllocCoTaskMem(inSize);
                if (!CredPackAuthenticationBuffer(CRED_PACK_GENERIC_CREDENTIALS, me.Name, "", inBuffer, ref inSize))
                    return Failed(Marshal.GetLastWin32Error());

                var info = new CREDUI_INFO
                {
                    cbSize = Marshal.SizeOf<CREDUI_INFO>(),
                    hwndParent = owner,
                    pszMessageText = message,
                    pszCaptionText = caption,
                };
                uint package = 0;
                int error = CredUIPromptForWindowsCredentials(ref info, 0, ref package, inBuffer, (uint)inSize,
                    out outBuffer, out outSize, IntPtr.Zero, CREDUIWIN_GENERIC);
                if (error == ERROR_CANCELLED) return new(true, 0, false, false, "");
                if (error != 0) return Failed(error);
            }

            int userLength = MaxUserName, domainLength = MaxDomain, passwordLength = MaxPassword;
            if (!CredUnPackAuthenticationBuffer(CRED_PACK_GENERIC_CREDENTIALS, outBuffer, outSize,
                    user, ref userLength, domain, ref domainLength, password, ref passwordLength))
                return Failed(Marshal.GetLastWin32Error());

            // "PC\user", ".\user", "DOMAIN\user", "MicrosoftAccount\x@y.com" or "x@y.com"
            string typed = Text(user);
            char[] userPart = new char[MaxUserName], domainPart = new char[MaxDomain];
            string name = typed;
            string? domainName = null;
            if (CredUIParseUserName(typed, userPart, userPart.Length, domainPart, domainPart.Length) == 0)
            {
                name = Text(userPart);
                domainName = Text(domainPart);
                if (domainName.Length == 0) domainName = null;
            }

            bool empty = password[0] == '\0';
            if (!LogonUser(name, domainName, password, LOGON32_LOGON_INTERACTIVE, LOGON32_PROVIDER_DEFAULT, out IntPtr token))
            {
                int logonError = Marshal.GetLastWin32Error();
                return new(false, logonError, empty, IsCurrentUser(name, domainName), new Win32Exception(logonError).Message);
            }

            try
            {
                using var them = new WindowsIdentity(token);
                using var me = WindowsIdentity.GetCurrent();
                return new(false, 0, empty, them.User == me.User, "");
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            Array.Clear(password);
            if (outBuffer != IntPtr.Zero)
            {
                Marshal.Copy(new byte[outSize], 0, outBuffer, (int)outSize);
                CoTaskMemFree(outBuffer);
            }
            if (inBuffer != IntPtr.Zero) Marshal.FreeCoTaskMem(inBuffer);
        }
    }

    /// <summary>Whether a typed account name is the user running this process (used when no logon token exists).</summary>
    public static bool IsCurrentUser(string user, string? domain)
    {
        if (string.IsNullOrEmpty(user)) return false;
        try
        {
            if (domain == ".") domain = Environment.MachineName;
            var account = string.IsNullOrEmpty(domain) ? new NTAccount(user) : new NTAccount(domain, user);
            var sid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
            using var me = WindowsIdentity.GetCurrent();
            return sid == me.User;
        }
        catch (SystemException)
        {
            return false; // unknown account, or the name could not be looked up
        }
    }

    private static PasswordAttempt Failed(int error) => new(false, error, false, false, new Win32Exception(error).Message);

    private static string Text(char[] buffer)
    {
        int end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? buffer.Length : end);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDUI_INFO
    {
        public int cbSize;
        public IntPtr hwndParent;
        public string pszMessageText;
        public string pszCaptionText;
        public IntPtr hbmBanner;
    }

    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    private static extern int CredUIPromptForWindowsCredentials(ref CREDUI_INFO uiInfo, int authError, ref uint authPackage,
        IntPtr inAuthBuffer, uint inAuthBufferSize, out IntPtr outAuthBuffer, out uint outAuthBufferSize, IntPtr save, int flags);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredPackAuthenticationBuffer(int flags, string userName, string password, IntPtr packedCredentials, ref int packedCredentialsSize);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredUnPackAuthenticationBuffer(int flags, IntPtr authBuffer, uint authBufferSize,
        [Out] char[] userName, ref int maxUserName, [Out] char[] domainName, ref int maxDomainName, [Out] char[] password, ref int maxPassword);

    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    private static extern int CredUIParseUserName(string userName, [Out] char[] user, int userBufferSize, [Out] char[] domain, int domainBufferSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUser(string userName, string? domain, char[] password, int logonType, int logonProvider, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);
}
