# Installs a downloaded RemoteSwitcher update once the app has exited, then starts the app again.
#
# UpdateHelper writes this file out of the app and runs it with Windows PowerShell 5.1 through
# [scriptblock]::Create, so there is no $PSScriptRoot and nothing newer than PowerShell 5.1 or C# 5 may be used.
#
# Result file: "<code> <version>". The code is the installer's exit code, or
#   -1  the helper failed (see helper-error.txt beside the result)
#   -2  the installer does not match its SHA-256
#   -3  the app did not exit in time
#   -4  the installer did not finish in time; the app is then not started again
param(
    [int]$AppPid,
    [string]$AppPath,
    [string]$Msi,
    [string]$Sha256,
    [string]$Version,
    [string]$ResultPath,
    [string]$LogPath,
    [string]$InstallLogPath,
    [bool]$Relaunch = $false,
    [string]$InstallerProgram = 'msiexec.exe',
    [int]$WaitSeconds = 60,
    [bool]$NoPanel = $false,
    [string]$MutexName = 'Local\RemoteSwitcher.Updating',
    [string]$ReadyEventName = 'Local\RemoteSwitcher.UpdatePanelReady',
    [string]$QuietArgument = '',
    [int]$InstallSeconds = 1200
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# The small card at the bottom right of the screen while the installer runs
$panelSource = @'
using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace RemoteSwitcher.Update
{
    // The app is gone while this shows, and a quiet installation shows nothing of its own
    public sealed class InstallPanel : Form
    {
        private const int TopMostStyle = 0x00000008;
        private const int ToolWindowStyle = 0x00000080;
        private const int NoActivateStyle = 0x08000000;

        private static InstallPanel current;
        private static Thread ui;

        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly System.Windows.Forms.Timer repaint = new System.Windows.Forms.Timer();
        private readonly float scale;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        public InstallPanel()
        {
            using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero)) { scale = screen.DpiX / 96f; }
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            BackColor = Color.FromArgb(0x1F, 0x1F, 0x23);
            Font = new Font("Malgun Gothic", 9f);
            ClientSize = new Size(Scaled(360), Scaled(88));
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(area.Right - Width - Scaled(16), area.Bottom - Height - Scaled(16));
            repaint.Interval = 50;
            repaint.Tick += delegate { Invalidate(); };
            repaint.Start();
        }

        // Shows the panel on a thread of its own: the script's thread is busy waiting for the installer
        public static bool Open()
        {
            ManualResetEvent shown = new ManualResetEvent(false);
            Exception failure = null;
            ui = new Thread(delegate()
            {
                try
                {
                    SetProcessDPIAware();
                    // A drawing error must not put up a dialog, or end the process and the installation with it
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                    Application.ThreadException += delegate { };
                    current = new InstallPanel();
                    current.Shown += delegate { shown.Set(); };
                    Application.Run(current);
                }
                catch (Exception error)
                {
                    failure = error;
                    shown.Set();
                }
            });
            ui.IsBackground = true;
            ui.SetApartmentState(ApartmentState.STA);
            ui.Start();
            bool up = shown.WaitOne(10000);
            if (failure != null) throw new InvalidOperationException(failure.Message, failure);
            return up;
        }

        public static void CloseAndWait()
        {
            InstallPanel panel = current;
            if (panel == null) return;
            try { panel.BeginInvoke(new MethodInvoker(panel.Close)); }
            catch (InvalidOperationException) { }
            ui.Join(5000);
        }

        // Topmost, never activated, not listed in Alt+Tab: the user goes on working where they are
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= TopMostStyle | NoActivateStyle | ToolWindowStyle;
                return parameters;
            }
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            TimeSpan time = clock.Elapsed;
            TextRenderer.DrawText(e.Graphics, "RemoteSwitcher 업데이트 설치 중…", Font,
                new Point(Scaled(14), Scaled(14)), Color.FromArgb(0xE8, 0xE8, 0xEA));
            string elapsed = "경과 " + ((int)time.TotalMinutes) + ":" + time.Seconds.ToString("00");
            TextRenderer.DrawText(e.Graphics, elapsed, Font,
                new Point(Scaled(14), Scaled(38)), Color.FromArgb(0x9A, 0x9A, 0xA2));

            // A quiet installation reports no progress, so the bar only shows that work goes on
            Rectangle track = new Rectangle(Scaled(16), Scaled(68), Scaled(328), Scaled(4));
            int length = track.Width / 3;
            int start = (int)(time.TotalMilliseconds / 1500 % 1 * (track.Width + length)) - length;
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(0x33, 0x33, 0x39)))
            {
                e.Graphics.FillRectangle(brush, track);
            }
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(0x3B, 0x82, 0xF6)))
            {
                Rectangle moving = new Rectangle(track.X + start, track.Y, length, track.Height);
                e.Graphics.FillRectangle(brush, Rectangle.Intersect(track, moving));
            }
        }

        private int Scaled(int value)
        {
            return (int)Math.Round(value * scale);
        }
    }
}
'@

function Write-Log([string]$Message) {
    try {
        $line = '{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
        Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
    } catch { }
}

# Renamed into place, so the app never reads half a result
function Write-Result([int]$Code) {
    $temp = $ResultPath + '.tmp'
    [System.IO.File]::WriteAllText($temp, "$Code $Version", [System.Text.Encoding]::ASCII)
    Move-Item -LiteralPath $temp -Destination $ResultPath -Force
}

# Copies of the app in this session that run from the installed path. Never matched by name: another
# installation, or another user's, is not ours to wait for.
function Get-AppProcess {
    $session = (Get-Process -Id $PID).SessionId
    Get-Process | Where-Object {
        if ($_.SessionId -ne $session) { return $false }
        $path = $null
        try { $path = $_.Path } catch { }
        $path -and [string]::Equals($path, $AppPath, [System.StringComparison]::OrdinalIgnoreCase)
    }
}

# False when the app is still running after the waits
function Wait-AppExit {
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    while (Get-Process -Id $AppPid -ErrorAction SilentlyContinue) {
        if ($clock.Elapsed.TotalSeconds -ge $WaitSeconds) { return $false }
        Start-Sleep -Milliseconds 250
    }
    $clock.Restart()
    while (Get-AppProcess) {
        if ($clock.Elapsed.TotalSeconds -ge 10) { return $false }
        Start-Sleep -Milliseconds 250
    }
    return $true
}

$mutex = $null
$owned = $false
$panelLoaded = $false
$marker = $null
$errorFile = $null
$code = -1

try {
    $folder = Split-Path -Parent $ResultPath
    $marker = Join-Path $folder 'relaunch.flag'
    $errorFile = Join-Path $folder 'helper-error.txt'

    # One installation at a time. The short wait is for the app looking at the mutex
    # (UpdateHelper.IsInstalling), which holds it for an instant.
    $mutex = New-Object System.Threading.Mutex($false, $MutexName)
    try { $owned = $mutex.WaitOne(1000) }
    catch [System.Threading.AbandonedMutexException] { $owned = $true }
    if (-not $owned) {
        Write-Log 'another installation is running, leaving it to that one'
        return
    }
    # install.log too: an attempt that fails before the installer runs must not be explained by the last one's log
    Remove-Item -LiteralPath $marker, $errorFile, $InstallLogPath -Force -ErrorAction SilentlyContinue
    Write-Log "installing $Version"

    if (-not $NoPanel) {
        try {
            Add-Type -TypeDefinition $panelSource -ReferencedAssemblies System.Windows.Forms, System.Drawing
            $panelLoaded = $true
            if (-not [RemoteSwitcher.Update.InstallPanel]::Open()) { Write-Log 'the panel did not appear' }
        } catch { Write-Log "panel failed: $($_.Exception.Message)" }
    }

    # The app waits for this before it closes, so there is no moment with nothing on the screen
    try {
        $ready = New-Object System.Threading.EventWaitHandle($false, [System.Threading.EventResetMode]::ManualReset, $ReadyEventName)
        [void]$ready.Set()
        $ready.Dispose()
    } catch { Write-Log "ready signal failed: $($_.Exception.Message)" }

    if (-not (Wait-AppExit)) {
        Write-Log 'the app did not exit, nothing installed'
        $code = -3
    }
    else {
        $hash = Get-FileHash -LiteralPath $Msi -Algorithm SHA256 -ErrorAction SilentlyContinue
        if (-not $hash -or $hash.Hash -ne $Sha256) {
            Write-Log 'the installer does not match its SHA-256, nothing installed'
            $code = -2
        }
        else {
            if ($InstallerProgram -eq 'msiexec.exe') {
                $InstallerProgram = Join-Path ([System.Environment]::SystemDirectory) 'msiexec.exe'
            }
            $arguments = @('/i', "`"$Msi`"", '/qn', '/norestart', '/l*v', "`"$InstallLogPath`"")
            Write-Log "running $InstallerProgram $arguments"
            # -NoNewWindow: a console installer (the tests use a batch file) gets no window of its own
            $installer = Start-Process -FilePath $InstallerProgram -ArgumentList $arguments -NoNewWindow -PassThru
            # Without -Wait, Windows PowerShell 5.1 has no exit code to give unless the handle was taken early
            $null = $installer.Handle
            if ($installer.WaitForExit($InstallSeconds * 1000)) {
                if ($null -eq $installer.ExitCode) { throw 'the installer gave no exit code' }
                $code = $installer.ExitCode
                Write-Log "installer exit code $code"
            }
            else {
                # Waiting on would keep the mutex, and with it any app the user starts closing itself. The installer
                # is left running: cutting an installation off halfway can leave no working app
                Write-Log "the installer did not finish within $InstallSeconds seconds"
                $code = -4
            }
        }
    }
    Write-Result $code
}
catch {
    $failure = $_
    $code = -1
    Write-Log "failed: $($failure.Exception.Message)"
    try {
        Write-Result $code
        Set-Content -LiteralPath $errorFile -Value ($failure | Out-String) -Encoding UTF8
    } catch { }
}
finally {
    if ($owned) { $mutex.ReleaseMutex() }
    if ($mutex) { $mutex.Dispose() }
    if ($panelLoaded) { try { [RemoteSwitcher.Update.InstallPanel]::CloseAndWait() } catch { } }
}

# $owned: a helper that never got going leaves the app, which is still running, alone.
# The marker is written by an app that was started while the installation ran, and closed itself.
# Not after -3, where the app still runs, nor after -4: the installer may still be at work, and an app started now
# would hold the files it replaces, which ends in a rollback or a forced close.
if ($owned -and $code -notin @(-3, -4) -and ($Relaunch -or (Test-Path -LiteralPath $marker))) {
    if (Test-Path -LiteralPath $AppPath) {
        try {
            $start = @{ FilePath = $AppPath; WorkingDirectory = (Split-Path -Parent $AppPath) }
            # Quiet only when nobody is waiting for the app: a marker means the user tried to start it meanwhile
            if ($QuietArgument -and -not (Test-Path -LiteralPath $marker)) { $start.ArgumentList = $QuietArgument }
            Start-Process @start
            Write-Log 'started the app'
        } catch { Write-Log "could not start the app: $($_.Exception.Message)" }
    }
    else { Write-Log 'the app is not there, not started' }
}
if ($owned) { Remove-Item -LiteralPath $marker -Force -ErrorAction SilentlyContinue }
