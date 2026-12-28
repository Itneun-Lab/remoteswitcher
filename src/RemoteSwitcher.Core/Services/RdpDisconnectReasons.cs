namespace RemoteSwitcher.Core.Services;

public enum RdpLogonFailure
{
    /// <summary>Not a refused logon (network, server, licensing, a normal disconnect, ...).</summary>
    None,
    /// <summary>The password was refused or has to be replaced: ask for it again.</summary>
    PasswordRejected,
    /// <summary>The account itself cannot sign in (unknown, disabled, restricted, locked, expired).</summary>
    AccountProblem
}

/// <summary>Reads the codes of the Microsoft RDP client control that mean a refused logon.</summary>
public static class RdpDisconnectReasons
{
    /// <summary>Extended disconnect reason exDiscReasonRdpEncInvalidCredentials.</summary>
    private const int ExtendedInvalidCredentials = 768;

    public static RdpLogonFailure ClassifyLogonFailure(int reason, int extendedReason)
    {
        if (extendedReason == ExtendedInvalidCredentials) return RdpLogonFailure.PasswordRejected;

        return reason switch
        {
            2055 // logon failed
                or 3847 // password expired
                or 4615 // password must be changed first
                => RdpLogonFailure.PasswordRejected,
            2567 // no such user
                or 2823 // account disabled
                or 3079 // account restriction
                or 3335 // account locked out
                or 3591 // account expired
                => RdpLogonFailure.AccountProblem,
            _ => RdpLogonFailure.None
        };
    }

    /// <summary>
    /// Whether an OnLogonError value only reports the progress of a logon that goes on (ARBITRATION_CODE_*, -2 to
    /// -7). Any other value (a refused password, LOGON_FAILED_OTHER handing over to the remote logon screen, a
    /// warning, an NTSTATUS, a code the documentation does not list) means the logon may not complete with the
    /// password typed here.
    /// </summary>
    public static bool IsLogonProgress(int logonError) => logonError is >= -7 and <= -2;
}
