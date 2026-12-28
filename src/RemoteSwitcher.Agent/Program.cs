using System.Net;
using System.Security.Principal;
using System.ServiceProcess;
using RemoteSwitcher.Agent.Helper;
using RemoteSwitcher.Agent.Native;
using RemoteSwitcher.Agent.Server;
using RemoteSwitcher.Protocol;

namespace RemoteSwitcher.Agent;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        AgentNative.SetProcessDpiAwarenessContext(AgentNative.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        return mode switch
        {
            "service" => RunService(args),
            "helper" => RunHelper(args),
            "console" => RunConsole(args),
            "fingerprint" => PrintFingerprint(),
            UserClipboardReader.Mode => UserClipboardReader.RunReader(pngOnly: args.Length > 1 && args[1] == UserClipboardReader.PngOnlyArgument),
            _ => ShowUsage(),
        };
    }

    private static int RunService(string[] args)
    {
        ServiceBase.Run(new AgentWindowsService(ReadPort(args)));
        return 0;
    }

    private static int RunHelper(string[] args)
    {
        string? pipe = ReadOption(args, "--pipe");
        int parent = int.TryParse(ReadOption(args, "--parent"), out int p) ? p : 0;
        bool machineWide = new WindowsIdentity(WindowsIdentity.GetCurrent().Token).IsSystem;
        var log = new AgentLog(AgentPaths.LogFile(machineWide, "helper"), "helper");
        if (pipe == null)
        {
            log.Error("helper mode needs --pipe");
            return 1;
        }
        return HelperHost.RunAsync(pipe, parent, log).GetAwaiter().GetResult();
    }

    /// <summary>Development mode: the server runs as the current user and the helper in the current session.</summary>
    private static int RunConsole(string[] args)
    {
        var log = new AgentLog(AgentPaths.LogFile(machineWide: false, "agent"), "console");
        var certificate = CertificateStore.LoadOrCreate(AgentPaths.DataDirectory(machineWide: false), machineWide: false);
        var server = new AgentServer(new AgentServerOptions(new IPEndPoint(IPAddress.IPv6Any, ReadPort(args)), certificate,
            new WindowsAuthenticator(log), new ConsoleHelperLauncher(), log)
        {
            Console = new WindowsConsoleSessionInfo(),
        });
        server.Start();
        log.Info($"Console agent started, fingerprint {CertificateStoreFingerprint(certificate)}");

        using var exit = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; exit.Set(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => exit.Set();
        exit.Wait();
        server.StopAsync().GetAwaiter().GetResult();
        return 0;
    }

    /// <summary>Shows the service's certificate fingerprint (read only: only the service creates the certificate).</summary>
    private static int PrintFingerprint()
    {
        string directory = AgentPaths.DataDirectory(machineWide: true);
        System.Security.Cryptography.X509Certificates.X509Certificate2? certificate = null;
        for (int i = 0; i < 20 && certificate == null; i++)
        {
            // Not from a folder or file a user owns: that certificate would not be the service's
            certificate = CertificateStore.TryLoadTrusted(directory, machineWide: true);
            if (certificate == null) Thread.Sleep(500); // the service may still be creating it on first start
        }

        System.Windows.Forms.MessageBox.Show(certificate == null
                ? "인증서를 아직 읽을 수 없습니다. 원격 도구 서비스가 실행 중인지 확인하세요 (관리자 권한 필요)."
                : $"원격 도구 인증서 지문:\n\n{CertificateStoreFingerprint(certificate)}\n\nRemoteSwitcher 앱의 호스트 편집 화면에 표시되는 지문과 같으면 올바른 PC에 연결된 것입니다.",
            "RemoteSwitcher 원격 도구");
        return 0;
    }

    private static int ShowUsage()
    {
        System.Windows.Forms.MessageBox.Show(
            "RemoteSwitcher 원격 도구는 설치 프로그램(RemoteSwitcherAgent_Setup.exe)으로 설치하면 Windows 서비스로 자동 실행됩니다.\n\n직접 실행할 필요가 없습니다.",
            "RemoteSwitcher 원격 도구");
        return 0;
    }

    internal static string CertificateStoreFingerprint(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate) =>
        Protocol.Client.CertificatePinning.Format(Protocol.Client.CertificatePinning.Fingerprint(certificate));

    private static int ReadPort(string[] args) =>
        int.TryParse(ReadOption(args, "--port"), out int port) && port is > 0 and < 65536 ? port : ProtocolConstants.DefaultPort;

    private static string? ReadOption(string[] args, string name)
    {
        int index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}

internal sealed class AgentWindowsService : ServiceBase
{
    private readonly int _port;
    private AgentServer? _server;
    private AgentLog? _log;

    public AgentWindowsService(int port)
    {
        _port = port;
        ServiceName = AgentPaths.ServiceName;
        CanStop = true;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        string dataDirectory = AgentPaths.DataDirectory(machineWide: true);
        // Before anything in it is read or written, the log included. A failure stops the start, and ServiceBase
        // records it, with the reason, in the Windows event log
        var setAside = DataDirectorySecurity.Prepare(dataDirectory);
        _log = new AgentLog(AgentPaths.LogFile(machineWide: true, "agent"), "service");
        foreach (var entry in setAside)
        {
            _log.Warn("Set aside and kept (a link, not owned by SYSTEM, Administrators or TrustedInstaller, or a file others could write): "
                + $"{entry.From} -> {entry.To}");
        }

        try
        {
            var certificate = CertificateStore.LoadOrCreate(dataDirectory, machineWide: true);
            _server = new AgentServer(new AgentServerOptions(new IPEndPoint(IPAddress.IPv6Any, _port), certificate,
                new WindowsAuthenticator(_log), new SessionHelperLauncher(_log), _log)
            {
                Console = new WindowsConsoleSessionInfo(),
                Sas = new WindowsSasSender(),
                UpdateDirectory = Path.Combine(dataDirectory, "update"),
                UpdateInstaller = new SilentInstaller(),
            });
            _server.Start();
            _log.Info($"Service started on port {_port}, fingerprint {Program.CertificateStoreFingerprint(certificate)}");
        }
        catch (Exception ex)
        {
            _log.Error("Service failed to start", ex);
            throw;
        }
    }

    protected override void OnStop() => StopServer();

    protected override void OnShutdown() => StopServer();

    private void StopServer()
    {
        try { _server?.StopAsync().Wait(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) { _log?.Error("Error while stopping", ex); }
        _log?.Info("Service stopped");
    }
}
