using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using RemoteSwitcher.Core.Security;
using RemoteSwitcher.Native.Security;

namespace RemoteSwitcher.App.Services;

public enum VerificationOutcome { Verified, Canceled, Failed }

public readonly record struct VerificationResult(VerificationOutcome Outcome, string? Message = null);

/// <summary>
/// Confirms that the person at the keyboard is the signed-in Windows user before saved passwords are shown or
/// exported: Windows Hello first, else the Windows account password. A screen-level gate: the passwords are
/// DPAPI-protected per user, so other programs running as this user are not stopped by it.
/// </summary>
public static class WindowsUserVerifier
{
    private const string Caption = "RemoteSwitcher";

    public static async Task<VerificationResult> VerifyAsync(Window owner, string reason)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(owner).Handle;
            var hello = await HelloInterop.RequestVerificationAsync(hwnd, reason);
            var decision = WindowsVerificationRules.AfterHello(hello.Result);

            // Verified or canceled means a prompt was on screen: note when it never came in front, to tell a changed
            // prompt window (not found) from Windows refusing the foreground (left behind)
            if (decision.Step is HelloStep.Passed or HelloStep.Canceled && hello.Focus != PromptFocusOutcome.InFront)
            {
                App.LogNote(hello.Focus switch
                {
                    PromptFocusOutcome.NotSeen => "Windows Hello 창을 찾지 못해 앞으로 가져오지 못했습니다.",
                    PromptFocusOutcome.OtherPromptOpen => "다른 프로그램의 Windows 보안 창이 열려 있어 Windows Hello 창을 앞으로 가져오지 않았습니다.",
                    PromptFocusOutcome.FoundOffScreen => "Windows Hello 창이 숨김(cloaked) 상태로만 보여 앞으로 가져오지 못했습니다.",
                    _ => "Windows Hello 창이 앱 뒤에 남아 앞으로 가져오지 못했습니다.",
                });
            }

            switch (decision.Step)
            {
                case HelloStep.Passed: return new(VerificationOutcome.Verified);
                case HelloStep.Canceled: return new(VerificationOutcome.Canceled);
                case HelloStep.Failed: return new(VerificationOutcome.Failed, decision.Message);
            }

            // Logged so a broken Hello call (wrong IID or slot) can be told apart from a PC without Hello
            App.LogNote(hello.Result is int result
                ? $"Windows Hello 사용 불가 (결과 {result}): Windows 비밀번호로 확인합니다."
                : $"Windows Hello 호출 실패 ({hello.FailedStep}, 0x{hello.HResult:X8}): Windows 비밀번호로 확인합니다.");
            return AskForPassword(hwnd, reason);
        }
        catch (Exception ex)
        {
            App.LogNote($"Windows 본인 확인 오류: {ex}");
            return new(VerificationOutcome.Failed, "Windows 본인 확인을 할 수 없습니다.");
        }
    }

    private static VerificationResult AskForPassword(IntPtr hwnd, string reason)
    {
        string message = reason;
        while (true)
        {
            var attempt = CredentialPrompt.Ask(hwnd, Caption, message);
            if (attempt.Canceled) return new(VerificationOutcome.Canceled);

            var decision = WindowsVerificationRules.AfterLogon(attempt.Error, attempt.PasswordWasEmpty, attempt.IsCurrentUser, attempt.ErrorText);
            switch (decision.Step)
            {
                case PasswordStep.Passed: return new(VerificationOutcome.Verified);
                case PasswordStep.Failed: return new(VerificationOutcome.Failed, decision.Message);
            }
            message = $"{reason}\n\n{decision.Message}";
        }
    }
}
