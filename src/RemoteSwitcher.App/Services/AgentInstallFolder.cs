using System.Diagnostics;
using System.IO;
using System.Windows;
using RemoteSwitcher.App.Views;

namespace RemoteSwitcher.App.Services;

/// <summary>The "agent" folder shipped next to the app, holding RemoteSwitcherAgent_Setup.exe.</summary>
public static class AgentInstallFolder
{
    public static string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "agent");

    public static void Open(Window? owner)
    {
        string folder = Path;
        if (!Directory.Exists(folder) || Directory.GetFiles(folder, "*.exe").Length == 0)
        {
            CustomMessageBox.Show(owner,
                $"원격 도구 설치 파일을 찾을 수 없습니다.\n\n{folder}\n\nRemoteSwitcher를 설치 프로그램으로 다시 설치하면 이 폴더에 함께 설치됩니다.",
                "원격 도구 설치",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });

        CustomMessageBox.Show(owner,
            "원격 도구 설치 방법\n\n" +
            "1. 원격 PC에 RDP로 접속합니다.\n" +
            "2. 열린 폴더의 RemoteSwitcherAgent_Setup.exe를 복사해 RDP 화면 안에 붙여넣습니다.\n" +
            "3. 원격 PC에서 설치 파일을 실행합니다 (관리자 권한).\n" +
            "4. 호스트 편집에서 연결 방식을 '라이브'로 바꾸거나, 호스트 우클릭 → '라이브로 열기'를 누릅니다.",
            "원격 도구 설치",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }
}
