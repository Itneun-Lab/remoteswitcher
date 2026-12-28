using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using RemoteSwitcher.Agent.Native;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Agent.Server;

public sealed record AuthOutcome(bool Success, AuthFailure Failure, string Message)
{
    public static AuthOutcome Ok { get; } = new(true, AuthFailure.None, "");
}

public interface IAuthenticator
{
    AuthOutcome Authenticate(string userName, string password);
}

public static class UserNameParser
{
    /// <summary>
    /// Splits a sign-in name for LogonUser: "DOMAIN\user" → (user, DOMAIN), ".\user" and "user" → (user, "."),
    /// "user@domain" → (user@domain, null) because LogonUser takes UPNs with a null domain.
    /// </summary>
    public static (string User, string? Domain) Parse(string userName)
    {
        userName = userName.Trim();
        int slash = userName.IndexOf('\\');
        if (slash >= 0)
        {
            string domain = userName[..slash];
            return (userName[(slash + 1)..], domain.Length == 0 ? "." : domain);
        }
        return userName.Contains('@') ? (userName, null) : (userName, ".");
    }
}

/// <summary>
/// Checks a Windows account with LogonUser and requires local Administrators membership, because a live
/// session can drive the sign-in screen and UAC prompts of the whole machine.
/// </summary>
public sealed class WindowsAuthenticator : IAuthenticator
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private readonly AgentLog _log;

    public WindowsAuthenticator(AgentLog log)
    {
        _log = log;
    }

    public AuthOutcome Authenticate(string userName, string password)
    {
        if (string.IsNullOrWhiteSpace(userName))
            return new AuthOutcome(false, AuthFailure.InvalidCredentials, "계정 이름이 비어 있습니다.");

        var (user, domain) = UserNameParser.Parse(userName);
        if (!AgentNative.LogonUser(user, domain, password, AgentNative.LOGON32_LOGON_NETWORK, AgentNative.LOGON32_PROVIDER_DEFAULT, out SafeAccessTokenHandle token))
        {
            int error = Marshal.GetLastWin32Error();
            _log.Warn($"LogonUser failed for '{userName}': {error} {new Win32Exception(error).Message}");
            return new AuthOutcome(false, AuthFailure.InvalidCredentials, "원격 PC의 Windows 계정 또는 비밀번호가 올바르지 않습니다.");
        }

        using (token)
        {
            if (!IsAdministrator(token))
            {
                return new AuthOutcome(false, AuthFailure.NotAdministrator,
                    "원격 제어는 원격 PC의 관리자(Administrators) 계정으로만 접속할 수 있습니다.");
            }
        }

        return AuthOutcome.Ok;
    }

    /// <summary>
    /// Network logons of local admins get a UAC-filtered token where Administrators is deny-only,
    /// so membership is read from the raw token groups instead of IsInRole.
    /// </summary>
    private static bool IsAdministrator(SafeAccessTokenHandle token)
    {
        using var identity = new WindowsIdentity(token.DangerousGetHandle());
        if (identity.Groups?.Contains(Administrators) == true) return true;

        AgentNative.GetTokenInformation(token, AgentNative.TOKEN_INFORMATION_CLASS.TokenGroups, IntPtr.Zero, 0, out int size);
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!AgentNative.GetTokenInformation(token, AgentNative.TOKEN_INFORMATION_CLASS.TokenGroups, buffer, size, out _))
                return false;

            int count = Marshal.ReadInt32(buffer);
            int entrySize = Marshal.SizeOf<AgentNative.SID_AND_ATTRIBUTES>();
            IntPtr first = buffer + IntPtr.Size; // TOKEN_GROUPS.GroupCount is padded to pointer size
            for (int i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<AgentNative.SID_AND_ATTRIBUTES>(first + i * entrySize);
                if (new SecurityIdentifier(entry.Sid) == Administrators) return true;
            }
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}

/// <summary>
/// Locks a source (IP) out after repeated failures. Failures older than the failure window no longer count,
/// and sources not seen for that long are forgotten, so the table cannot grow without bound.
/// </summary>
public sealed class AuthLockout
{
    private const int PruneAbove = 256;

    private readonly int _maxFailures;
    private readonly TimeSpan _lockoutDuration;
    private readonly TimeSpan _failureWindow;
    private readonly Func<DateTime> _clock;
    private readonly Dictionary<string, (int Failures, DateTime LockedUntil, DateTime LastFailure)> _entries = new();
    private readonly object _lock = new();

    public AuthLockout(int maxFailures = 5, TimeSpan? lockoutDuration = null, Func<DateTime>? clock = null, TimeSpan? failureWindow = null)
    {
        _maxFailures = maxFailures;
        _lockoutDuration = lockoutDuration ?? TimeSpan.FromSeconds(60);
        _failureWindow = failureWindow ?? TimeSpan.FromMinutes(15);
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public int TrackedSources { get { lock (_lock) return _entries.Count; } }

    public bool IsLocked(string key, out TimeSpan remaining)
    {
        lock (_lock)
        {
            remaining = TimeSpan.Zero;
            if (!_entries.TryGetValue(key, out var entry)) return false;
            var now = _clock();
            if (entry.LockedUntil > now)
            {
                remaining = entry.LockedUntil - now;
                return true;
            }
            return false;
        }
    }

    public void RecordFailure(string key)
    {
        lock (_lock)
        {
            var now = _clock();
            if (_entries.Count >= PruneAbove) Prune(now);

            _entries.TryGetValue(key, out var entry);
            if ((entry.LockedUntil != default && entry.LockedUntil <= now) || now - entry.LastFailure > _failureWindow)
            {
                entry = default; // a served lockout, or failures long ago, start a fresh count
            }
            entry.Failures++;
            entry.LastFailure = now;
            if (entry.Failures >= _maxFailures)
            {
                entry.LockedUntil = now + _lockoutDuration;
            }
            _entries[key] = entry;
        }
    }

    /// <summary>Forgets sources that are neither locked nor failed recently.</summary>
    private void Prune(DateTime now)
    {
        foreach (var (key, entry) in _entries.ToList())
        {
            if (entry.LockedUntil <= now && now - entry.LastFailure > _failureWindow) _entries.Remove(key);
        }
    }

    public void RecordSuccess(string key)
    {
        lock (_lock) _entries.Remove(key);
    }
}
