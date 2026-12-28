using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using RemoteSwitcher.Agent.Native;
using RemoteSwitcher.Protocol;

namespace RemoteSwitcher.Agent.Server;

/// <summary>A running helper process (or a fake in tests) reachable through a framed pipe.</summary>
public interface IHelperConnection : IAsyncDisposable
{
    FramedConnection Connection { get; }

    /// <summary>The console session the helper runs in; used to notice session switches.</summary>
    uint SessionId { get; }

    void Kill();
}

public interface IHelperLauncher
{
    Task<IHelperConnection> LaunchAsync(CancellationToken cancellationToken);
}

/// <summary>Owns the helper process plus its pipe.</summary>
internal sealed class ProcessHelperConnection : IHelperConnection
{
    private readonly Process? _process;
    private readonly NamedPipeServerStream _pipe;

    public ProcessHelperConnection(Process? process, NamedPipeServerStream pipe, uint sessionId)
    {
        _process = process;
        _pipe = pipe;
        SessionId = sessionId;
        Connection = new FramedConnection(pipe);
        Connection.Start();
    }

    public FramedConnection Connection { get; }
    public uint SessionId { get; }

    public void Kill()
    {
        try
        {
            if (_process is { HasExited: false }) _process.Kill();
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await Connection.DisposeAsync().ConfigureAwait(false);
        // The closed pipe makes the helper exit on its own after lifting keys and buttons still held on
        // the remote PC; killing it at once would leave them stuck down
        if (_process != null)
        {
            try
            {
                await _process.WaitForExitAsync().WaitAsync(HelperExitGrace).ConfigureAwait(false);
            }
            catch (TimeoutException) { }
            catch (InvalidOperationException) { }
        }
        Kill();
        _process?.Dispose();
    }

    private static readonly TimeSpan HelperExitGrace = TimeSpan.FromSeconds(3);
}

public static class HelperPipes
{
    /// <summary>
    /// A one-instance pipe only SYSTEM, Administrators and the owner may open, so other users on the
    /// machine cannot pose as the helper.
    /// </summary>
    public static NamedPipeServerStream Create(string name, bool allowCurrentUser)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        if (allowCurrentUser)
        {
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 1024 * 1024, 1024 * 1024, security);
    }

    public static string NewName() => "RemoteSwitcherAgent-" + Guid.NewGuid().ToString("N");

    public static async Task WaitForHelperAsync(NamedPipeServerStream pipe, Process? process, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var connectTask = pipe.WaitForConnectionAsync(timeout.Token);
        if (process != null)
        {
            var exited = process.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(connectTask, exited).ConfigureAwait(false) == exited && !connectTask.IsCompleted)
            {
                throw new InvalidOperationException($"Helper exited with code {process.ExitCode} before connecting.");
            }
        }
        await connectTask.ConfigureAwait(false);
    }
}

/// <summary>Console (development) mode: the helper runs as the current user in the current session.</summary>
public sealed class ConsoleHelperLauncher : IHelperLauncher
{
    private readonly string _executable;

    public ConsoleHelperLauncher(string? executable = null)
    {
        _executable = executable ?? Environment.ProcessPath!;
    }

    public async Task<IHelperConnection> LaunchAsync(CancellationToken cancellationToken)
    {
        string name = HelperPipes.NewName();
        var pipe = HelperPipes.Create(name, allowCurrentUser: true);
        Process? process = null;
        try
        {
            process = Process.Start(new ProcessStartInfo(_executable, $"helper --pipe {name} --parent {Environment.ProcessId}")
            {
                UseShellExecute = false,
            }) ?? throw new InvalidOperationException("Could not start the helper process.");

            await HelperPipes.WaitForHelperAsync(pipe, process, cancellationToken).ConfigureAwait(false);
            AgentNative.ProcessIdToSessionId((uint)Environment.ProcessId, out uint sessionId);
            return new ProcessHelperConnection(process, pipe, sessionId);
        }
        catch
        {
            try { process?.Kill(); } catch { }
            process?.Dispose();
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>
/// Service mode: starts the helper as SYSTEM inside the active console session, so it can see and drive the
/// physical screen including the sign-in and UAC (Winlogon) desktops.
/// </summary>
public sealed class SessionHelperLauncher : IHelperLauncher
{
    private readonly AgentLog _log;

    public SessionHelperLauncher(AgentLog log)
    {
        _log = log;
    }

    public async Task<IHelperConnection> LaunchAsync(CancellationToken cancellationToken)
    {
        uint sessionId = AgentNative.WTSGetActiveConsoleSessionId();
        if (sessionId == 0xFFFFFFFF)
            throw new InvalidOperationException("No console session is attached right now.");

        string name = HelperPipes.NewName();
        var pipe = HelperPipes.Create(name, allowCurrentUser: false);
        Process? process = null;
        try
        {
            int processId = StartInSession(sessionId, $"\"{Environment.ProcessPath}\" helper --pipe {name} --parent {Environment.ProcessId}");
            process = Process.GetProcessById(processId);
            _log.Info($"Helper {processId} started in session {sessionId}");

            await HelperPipes.WaitForHelperAsync(pipe, process, cancellationToken).ConfigureAwait(false);
            return new ProcessHelperConnection(process, pipe, sessionId);
        }
        catch
        {
            try { process?.Kill(); } catch { }
            process?.Dispose();
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static int StartInSession(uint sessionId, string commandLine)
    {
        if (!AgentNative.OpenProcessToken(AgentNative.GetCurrentProcess(), AgentNative.TOKEN_ALL_ACCESS, out SafeAccessTokenHandle processToken))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcessToken");

        using (processToken)
        {
            if (!AgentNative.DuplicateTokenEx(processToken, AgentNative.TOKEN_ALL_ACCESS, IntPtr.Zero, AgentNative.SecurityImpersonation, AgentNative.TokenPrimary, out SafeAccessTokenHandle token))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx");

            using (token)
            {
                int session = (int)sessionId;
                if (!AgentNative.SetTokenInformation(token, AgentNative.TOKEN_INFORMATION_CLASS.TokenSessionId, ref session, sizeof(int)))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetTokenInformation(TokenSessionId)");

                AgentNative.CreateEnvironmentBlock(out IntPtr environment, token, false);
                try
                {
                    var startup = new AgentNative.STARTUPINFO
                    {
                        cb = Marshal.SizeOf<AgentNative.STARTUPINFO>(),
                        lpDesktop = @"winsta0\default",
                    };
                    uint flags = AgentNative.CREATE_NO_WINDOW | (environment != IntPtr.Zero ? AgentNative.CREATE_UNICODE_ENVIRONMENT : 0);
                    if (!AgentNative.CreateProcessAsUser(token, null, commandLine, IntPtr.Zero, IntPtr.Zero, false, flags, environment,
                            Path.GetDirectoryName(Environment.ProcessPath), ref startup, out var info))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessAsUser");

                    AgentNative.CloseHandle(info.hThread);
                    AgentNative.CloseHandle(info.hProcess);
                    return (int)info.dwProcessId;
                }
                finally
                {
                    if (environment != IntPtr.Zero) AgentNative.DestroyEnvironmentBlock(environment);
                }
            }
        }
    }
}
