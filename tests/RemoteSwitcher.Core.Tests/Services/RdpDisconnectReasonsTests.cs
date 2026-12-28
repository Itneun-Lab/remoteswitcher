using RemoteSwitcher.Core.Services;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Services;

public class RdpDisconnectReasonsTests
{
    [Theory]
    [InlineData(2055, 0, RdpLogonFailure.PasswordRejected)]
    [InlineData(3847, 0, RdpLogonFailure.PasswordRejected)]
    [InlineData(4615, 0, RdpLogonFailure.PasswordRejected)]
    [InlineData(3, 768, RdpLogonFailure.PasswordRejected)]
    [InlineData(2567, 0, RdpLogonFailure.AccountProblem)]
    [InlineData(2823, 0, RdpLogonFailure.AccountProblem)]
    [InlineData(3079, 0, RdpLogonFailure.AccountProblem)]
    [InlineData(3335, 0, RdpLogonFailure.AccountProblem)]
    [InlineData(3591, 0, RdpLogonFailure.AccountProblem)]
    public void ClassifyLogonFailure_RefusedLogon_IsRecognized(int reason, int extendedReason, RdpLogonFailure expected)
    {
        Assert.Equal(expected, RdpDisconnectReasons.ClassifyLogonFailure(reason, extendedReason));
    }

    [Theory]
    [InlineData(1)] // closed by this client
    [InlineData(3)] // closed by the server
    [InlineData(264)] // timed out
    [InlineData(516)] // cannot connect
    [InlineData(2056)] // licensing
    [InlineData(2308)] // socket closed
    [InlineData(6919)] // certificate expired
    public void ClassifyLogonFailure_OtherDisconnects_KeepThePassword(int reason)
    {
        Assert.Equal(RdpLogonFailure.None, RdpDisconnectReasons.ClassifyLogonFailure(reason, 0));
    }

    [Theory]
    [InlineData(-2, true)] // ARBITRATION_CODE_CONTINUE_LOGON
    [InlineData(-5, true)]
    [InlineData(-7, true)]
    [InlineData(-1, false)] // ERROR_CODE_ACCESS_DENIED
    [InlineData(0, false)] // LOGON_FAILED_BAD_PASSWORD
    [InlineData(1, false)] // LOGON_FAILED_UPDATE_PASSWORD
    [InlineData(2, false)] // LOGON_FAILED_OTHER: the remote logon screen takes over
    [InlineData(3, false)] // LOGON_WARNING
    [InlineData(-8, false)] // not documented
    [InlineData(-1073741715, false)] // STATUS_LOGON_FAILURE
    [InlineData(-1073741714, false)] // STATUS_ACCOUNT_RESTRICTION
    [InlineData(-1073741276, false)] // STATUS_PASSWORD_MUST_CHANGE
    public void IsLogonProgress_OnlyArbitrationCodes(int logonError, bool expected)
    {
        Assert.Equal(expected, RdpDisconnectReasons.IsLogonProgress(logonError));
    }
}
