using System.Collections.Generic;
using System.Linq;
using RemoteSwitcher.Core.Models;

namespace RemoteSwitcher.Core.Security;

/// <summary>What to do after the Windows Hello step.</summary>
public enum HelloStep { Passed, AskForPassword, Canceled, Failed }

public readonly record struct HelloDecision(HelloStep Step, string? Message = null);

/// <summary>What to do after a password typed into the Windows Security prompt was tried.</summary>
public enum PasswordStep { Passed, AskAgain, Failed }

public readonly record struct PasswordDecision(PasswordStep Step, string? Message = null);

/// <summary>
/// When saved passwords may be shown or exported, and what each Windows answer means. The Windows calls
/// themselves live in RemoteSwitcher.Native; this is only the decisions, so they can be tested.
/// </summary>
public static class WindowsVerificationRules
{
    // Windows.Security.Credentials.UI.UserConsentVerificationResult
    public const int Verified = 0, DeviceNotPresent = 1, NotConfiguredForUser = 2, DisabledByPolicy = 3,
        DeviceBusy = 4, RetriesExhausted = 5, Canceled = 6;

    // LogonUser errors
    public const int ErrorLogonFailure = 1326, ErrorAccountRestriction = 1327;

    /// <param name="result">The Hello result, or null when Hello could not be called at all.</param>
    public static HelloDecision AfterHello(int? result) => result switch
    {
        null or DeviceNotPresent or NotConfiguredForUser or DisabledByPolicy => new(HelloStep.AskForPassword),
        Verified => new(HelloStep.Passed),
        Canceled => new(HelloStep.Canceled),
        DeviceBusy => new(HelloStep.Failed, "Windows Hello 장치가 사용 중입니다. 잠시 후 다시 시도하세요."),
        RetriesExhausted => new(HelloStep.Failed, "Windows Hello 확인에 여러 번 실패했습니다."),
        _ => new(HelloStep.Failed, "Windows Hello 확인에 실패했습니다."),
    };

    /// <param name="logonError">0 when LogonUser succeeded, else its Win32 error (or the prompt's).</param>
    /// <param name="passwordWasEmpty">The password box was left empty.</param>
    /// <param name="isCurrentUser">The account typed (or logged on) is the user running the app.</param>
    /// <param name="errorText">Windows' text for <paramref name="logonError"/>, shown for unexpected errors.</param>
    public static PasswordDecision AfterLogon(int logonError, bool passwordWasEmpty, bool isCurrentUser, string errorText)
    {
        // A blank-password account is refused by LogonUser with 1327; such a PC lets anyone sign in anyway
        bool accountAccepted = logonError == 0 || (logonError == ErrorAccountRestriction && passwordWasEmpty);
        if (accountAccepted)
        {
            return isCurrentUser
                ? new(PasswordStep.Passed)
                : new(PasswordStep.AskAgain, "지금 로그인한 Windows 계정의 비밀번호를 입력하세요.");
        }
        if (logonError == ErrorLogonFailure) return new(PasswordStep.AskAgain, "비밀번호가 올바르지 않습니다.");
        return new(PasswordStep.Failed, errorText);
    }

    /// <summary>The edit dialog checks once before showing the password it was opened with; typed text needs no check.</summary>
    public static bool RevealNeedsVerification(string passwordWhenOpened, bool verifiedInThisDialog)
        => !verifiedInThisDialog && !string.IsNullOrEmpty(passwordWhenOpened);

    /// <summary>Export writes every stored password into the backup.</summary>
    public static bool ExportNeedsVerification(IEnumerable<HostProfile> hosts)
        => hosts.Any(h => !string.IsNullOrEmpty(h.EncryptedPassword));
}
