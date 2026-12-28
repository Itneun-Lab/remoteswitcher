using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace RemoteSwitcher.Native.Security;

/// <summary>
/// Windows Hello's answer: the UserConsentVerificationResult, or the failing call and its HRESULT; and whether its
/// prompt came in front.
/// </summary>
public readonly record struct HelloResult(int? Result, int HResult = 0, string? FailedStep = null,
    PromptFocusOutcome Focus = PromptFocusOutcome.NotSeen);

/// <summary>
/// Windows Hello (PIN, fingerprint, face) through IUserConsentVerifierInterop, called directly: .NET 8 has no
/// built-in WinRT marshalling, and the Windows SDK projection would add a 24 MB assembly to the app.
/// IIDs and vtable order are from Windows SDK 10.0.26100 (um/UserConsentVerifierInterop.h, winrt/AsyncInfo.h,
/// winrt/windows.security.credentials.ui.h). Slots 0-5 are IUnknown and IInspectable.
/// Async methods may not contain unsafe code, so every pointer call is in its own small method.
/// </summary>
public static class HelloInterop
{
    private const string ClassName = "Windows.Security.Credentials.UI.UserConsentVerifier";
    private static readonly Guid IidUserConsentVerifierInterop = new("39E050C3-4E74-441A-8DC0-B81104DF949C");
    private static readonly Guid IidAsyncOperationOfResult = new("FD596FFD-2318-558F-9DBE-D21DF43764A5");
    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-C000-000000000046");

    // Windows.Foundation.AsyncStatus
    private const int Started = 0, AsyncCanceled = 2, AsyncError = 3;
    private const int ResultCanceled = 6;

    /// <summary>HRESULT of getting the Hello interop factory (0 = usable). Shows nothing.</summary>
    public static int CheckActivation()
    {
        int hr = CreateFactory(out IntPtr factory);
        if (factory != IntPtr.Zero) Marshal.Release(factory);
        return hr;
    }

    /// <summary>
    /// Shows the Hello prompt over <paramref name="owner"/> and waits for it on the calling thread (the UI thread:
    /// the COM objects never leave it). Windows may open the prompt behind this app, so the wait brings it in front.
    /// </summary>
    public static async Task<HelloResult> RequestVerificationAsync(IntPtr owner, string message)
    {
        IntPtr factory = IntPtr.Zero, operation = IntPtr.Zero, info = IntPtr.Zero;
        var focus = new HelloPromptFocus();
        try
        {
            int hr = CreateFactory(out factory);
            if (hr < 0) return new(null, hr, "RoGetActivationFactory");

            focus.IgnorePromptsOnScreenNow();
            hr = Request(factory, owner, message, out operation);
            if (hr < 0) return new(null, hr, "RequestVerificationForWindowAsync");
            // Only once a prompt is on its way: the grant lets any process take the foreground until the next input
            HelloPromptFocus.AllowPromptToComeForward();

            Guid iid = IidAsyncInfo;
            hr = Marshal.QueryInterface(operation, ref iid, out info);
            if (hr < 0) return new(null, hr, "QueryInterface(IAsyncInfo)");

            var waited = Stopwatch.StartNew();
            int status;
            while (true)
            {
                hr = GetInt(info, 7, out status); // IAsyncInfo.get_Status
                if (hr < 0) return new(null, hr, "IAsyncInfo.get_Status", focus.Outcome);
                if (status != Started) break;
                focus.Check(waited.Elapsed);
                await Task.Delay(50);
            }

            if (status == AsyncCanceled) return new(ResultCanceled, Focus: focus.Outcome);
            if (status == AsyncError)
            {
                hr = GetInt(info, 8, out int error); // IAsyncInfo.get_ErrorCode
                return new(null, hr < 0 ? hr : error, "async operation", focus.Outcome);
            }

            hr = GetInt(operation, 8, out int result); // IAsyncOperation<T>.GetResults
            return hr < 0 ? new(null, hr, "GetResults", focus.Outcome) : new(result, Focus: focus.Outcome);
        }
        finally
        {
            if (info != IntPtr.Zero) Marshal.Release(info);
            if (operation != IntPtr.Zero) Marshal.Release(operation);
            if (factory != IntPtr.Zero) Marshal.Release(factory);
        }
    }

    private static int CreateFactory(out IntPtr factory)
    {
        factory = IntPtr.Zero;
        int hr = WindowsCreateString(ClassName, ClassName.Length, out IntPtr name);
        if (hr < 0) return hr;
        try
        {
            Guid iid = IidUserConsentVerifierInterop;
            return RoGetActivationFactory(name, ref iid, out factory);
        }
        finally
        {
            WindowsDeleteString(name);
        }
    }

    private static unsafe int Request(IntPtr factory, IntPtr owner, string message, out IntPtr operation)
    {
        operation = IntPtr.Zero;
        int hr = WindowsCreateString(message, message.Length, out IntPtr text);
        if (hr < 0) return hr;
        try
        {
            Guid iid = IidAsyncOperationOfResult;
            IntPtr result = IntPtr.Zero;
            var request = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, Guid*, IntPtr*, int>)Slot(factory, 6);
            hr = request(factory, owner, text, &iid, &result);
            operation = result;
            return hr;
        }
        finally
        {
            WindowsDeleteString(text);
        }
    }

    /// <summary>Calls a method that only returns a 32-bit value (get_Status, get_ErrorCode, GetResults of an enum).</summary>
    private static unsafe int GetInt(IntPtr comObject, int slot, out int value)
    {
        int result = 0;
        var call = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(comObject, slot);
        int hr = call(comObject, &result);
        value = result;
        return hr;
    }

    private static unsafe IntPtr Slot(IntPtr comObject, int index) => (*(IntPtr**)comObject)[index];

    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);
}
