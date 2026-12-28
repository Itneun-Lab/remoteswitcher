using System.Collections.Generic;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Security;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Security;

public class WindowsVerificationRulesTests
{
    [Fact]
    public void HelloVerified_Passes()
    {
        Assert.Equal(HelloStep.Passed, WindowsVerificationRules.AfterHello(WindowsVerificationRules.Verified).Step);
    }

    [Theory]
    [InlineData(1)] // DeviceNotPresent
    [InlineData(2)] // NotConfiguredForUser
    [InlineData(3)] // DisabledByPolicy
    public void HelloUnavailable_AsksForThePassword(int result)
    {
        Assert.Equal(HelloStep.AskForPassword, WindowsVerificationRules.AfterHello(result).Step);
    }

    [Fact]
    public void HelloThatCouldNotBeCalled_AsksForThePassword()
    {
        Assert.Equal(HelloStep.AskForPassword, WindowsVerificationRules.AfterHello(null).Step);
    }

    [Fact]
    public void HelloCanceled_Stops_WithoutASecondPrompt()
    {
        var decision = WindowsVerificationRules.AfterHello(WindowsVerificationRules.Canceled);
        Assert.Equal(HelloStep.Canceled, decision.Step);
        Assert.Null(decision.Message);
    }

    [Theory]
    [InlineData(4, "사용 중")]      // DeviceBusy
    [InlineData(5, "여러 번")]      // RetriesExhausted
    [InlineData(99, "실패했습니다")] // a value this version does not know
    public void HelloFailures_Stop_WithAReason(int result, string expected)
    {
        var decision = WindowsVerificationRules.AfterHello(result);
        Assert.Equal(HelloStep.Failed, decision.Step);
        Assert.Contains(expected, decision.Message);
    }

    [Fact]
    public void RightPassword_OfTheSignedInUser_Passes()
    {
        Assert.Equal(PasswordStep.Passed, WindowsVerificationRules.AfterLogon(0, passwordWasEmpty: false, isCurrentUser: true, "").Step);
    }

    [Fact]
    public void RightPassword_OfAnotherAccount_AsksAgain()
    {
        var decision = WindowsVerificationRules.AfterLogon(0, passwordWasEmpty: false, isCurrentUser: false, "");
        Assert.Equal(PasswordStep.AskAgain, decision.Step);
        Assert.Contains("로그인한 Windows 계정", decision.Message);
    }

    [Fact]
    public void WrongPassword_AsksAgain()
    {
        var decision = WindowsVerificationRules.AfterLogon(WindowsVerificationRules.ErrorLogonFailure, false, true, "");
        Assert.Equal(PasswordStep.AskAgain, decision.Step);
        Assert.Contains("올바르지 않습니다", decision.Message);
    }

    [Fact]
    public void EmptyPassword_OfASignedInUserWithoutOne_Passes()
    {
        // LogonUser refuses blank-password accounts with ERROR_ACCOUNT_RESTRICTION; anyone at the PC can sign in anyway
        Assert.Equal(PasswordStep.Passed,
            WindowsVerificationRules.AfterLogon(WindowsVerificationRules.ErrorAccountRestriction, passwordWasEmpty: true, isCurrentUser: true, "").Step);
    }

    [Fact]
    public void EmptyPassword_OfAnotherAccountWithoutOne_AsksAgain()
    {
        Assert.Equal(PasswordStep.AskAgain,
            WindowsVerificationRules.AfterLogon(WindowsVerificationRules.ErrorAccountRestriction, passwordWasEmpty: true, isCurrentUser: false, "").Step);
    }

    [Fact]
    public void AccountRestriction_WithATypedPassword_Fails()
    {
        // 1327 also means logon hours, workstation limits, ...: only a blank password proves the account has none
        var decision = WindowsVerificationRules.AfterLogon(WindowsVerificationRules.ErrorAccountRestriction, passwordWasEmpty: false, isCurrentUser: true, "계정 제한");
        Assert.Equal(PasswordStep.Failed, decision.Step);
        Assert.Equal("계정 제한", decision.Message);
    }

    [Fact]
    public void OtherErrors_Fail_WithWindowsText()
    {
        var decision = WindowsVerificationRules.AfterLogon(1909, false, true, "계정이 잠겼습니다.");
        Assert.Equal(PasswordStep.Failed, decision.Step);
        Assert.Equal("계정이 잠겼습니다.", decision.Message);
    }

    [Fact]
    public void Reveal_NeedsVerification_OnlyForAPasswordTheDialogOpenedWith_AndOnlyOnce()
    {
        Assert.True(WindowsVerificationRules.RevealNeedsVerification("secret", verifiedInThisDialog: false));
        Assert.False(WindowsVerificationRules.RevealNeedsVerification("secret", verifiedInThisDialog: true));
        Assert.False(WindowsVerificationRules.RevealNeedsVerification("", verifiedInThisDialog: false)); // new host / none stored
    }

    [Fact]
    public void Export_NeedsVerification_OnlyWhenAPasswordIsStored()
    {
        var withoutPasswords = new List<HostProfile> { new() { Name = "a" }, new() { Name = "b" } };
        var withOne = new List<HostProfile> { new() { Name = "a" }, new() { Name = "b", EncryptedPassword = "AQID" } };

        Assert.False(WindowsVerificationRules.ExportNeedsVerification(new List<HostProfile>()));
        Assert.False(WindowsVerificationRules.ExportNeedsVerification(withoutPasswords));
        Assert.True(WindowsVerificationRules.ExportNeedsVerification(withOne));
    }
}
