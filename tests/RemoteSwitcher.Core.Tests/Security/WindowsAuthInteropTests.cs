using System;
using System.Threading;
using RemoteSwitcher.Native.Security;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Security;

/// <summary>Native checks that show no window. The Hello and password prompts themselves are checked by hand.</summary>
public class WindowsAuthInteropTests
{
    [Fact]
    public void HelloInterop_CanBeActivated_OnAnStaThread()
    {
        // A wrong class name or interop IID fails here instead of silently falling back to the password prompt
        int hr = -1;
        var thread = new Thread(() => hr = HelloInterop.CheckActivation());
        thread.SetApartmentState(ApartmentState.STA); // like the WPF UI thread
        thread.Start();
        thread.Join();

        Assert.Equal(0, hr);
    }

    [Fact]
    public void TheSignedInUser_IsRecognised_InEveryWayItCanBeTyped()
    {
        string user = Environment.UserName;
        Assert.True(CredentialPrompt.IsCurrentUser(user, null));
        Assert.True(CredentialPrompt.IsCurrentUser(user, Environment.UserDomainName));
    }

    [Fact]
    public void OtherOrUnknownAccounts_AreNotTheSignedInUser()
    {
        Assert.False(CredentialPrompt.IsCurrentUser($"rs-nobody-{Guid.NewGuid():N}"[..20], null));
        Assert.False(CredentialPrompt.IsCurrentUser("", null));
    }
}
