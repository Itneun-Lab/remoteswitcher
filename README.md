# 🔄 RemoteSwitcher

<div align="center">

![.NET 8.0](https://img.shields.io/badge/.NET-8.0_WPF-512BD4?style=flat-square&logo=dotnet)
![Platform](https://img.shields.io/badge/Platform-Windows_10_%2F_11_(x64)-0078D6?style=flat-square&logo=windows)
![Protocol](https://img.shields.io/badge/Protocol-RDP_ActiveX-00A4EF?style=flat-square)
![Security](https://img.shields.io/badge/Security-Windows_DPAPI-success?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-blue?style=flat-square)

**단일 창에서 여러 Windows 원격 데스크톱(RDP) 세션을 딜레이 없이 전환하며 관리하는 모던 원격 매니저**

[주요 기능](#-주요-기능) • [단축키 안내](#-단축키-안내) • [아키텍처](#-시스템-아키텍처) • [시작하기](#-시작하기) • [인스톨러 빌드](#-인스톨러-생성)

</div>

---

## 📌 소개 (Overview)

**RemoteSwitcher**는 여러 대의 Windows 서버 및 원격 PC를 관리하는 엔지니어, 개발자, 시스템 관리자를 위한 원격 데스크톱 매니저입니다.

기존 원격 데스크톱 연결(mstsc)처럼 작업 표시줄에 창이 수십 개 분산되는 문제를 해결하고, **단 하나의 일관된 창 내부에서 사이드바 호스트 목록으로 여러 원격 세션을 0초 만에 전환**할 수 있습니다.

```
┌────────────────────────────────────────────────────────────────────────┐
│ 🔄 RemoteSwitcher - Dev Server (192.168.1.10)        ☰  ⚙️  ❓  ⛶  ─  ❐  ✕ │
├──────────────┬─────────────────────────────────────────────────────────┤
│ 📁 개발 서버 (2) │                                                         │
│   ● Dev 1    │                                                         │
│   ● Dev 2    │                   원격 데스크톱 세션 화면                  │
│ 📁 운영 서버 (3) │                     (Smart Sizing 지원)                 │
│   ● Prod DB  │                                                         │
│   ● Prod Web │                                                         │
└──────────────┴─────────────────────────────────────────────────────────┘
```

---

## ✨ 주요 기능 (Key Features)

### 1. ⚡ 딜레이 없는 0초 세션 스위칭 (Instant Switching)
- 모든 활성 세션이 백그라운드에서 동시 유지되어, 세션 전환 시 재접속 딜레이나 깜빡임 없이 즉시 작업 화면으로 복귀합니다.
- **RDP 영속 비트맵 캐싱(`BitmapPersistence`)** 및 **패킷 압축**으로 스위칭 반응성을 극대화했습니다.
- **원격 PC 확인**: 원격 PC의 인증서를 확인할 수 없으면 mstsc처럼 경고 창을 띄웁니다. 믿을 수 있는 PC라면 경고 창에서 다음부터 묻지 않도록 고를 수 있습니다.

### 2. 🗂️ 사이드바에서 바로 세션 전환
- 사이드바에서 호스트를 클릭하면 열려 있는 세션으로 즉시 전환합니다. 열려 있지 않으면 연결할지 묻습니다.
- 호스트 줄의 `▶`·`⏹` 버튼이나 우클릭 메뉴로 세션을 연결하고 끊습니다.
- 호스트마다 상태 점으로 연결 상태를 표시합니다.

### 3. 📁 컴팩트 계층형 트리 호스트 목록 (Tree View)
- **그룹/폴더별 분류**: `[운영 서버]`, `[개발 DB]`, `[AWS]` 등 원하는 카테고리로 접고 펼칠 수 있습니다.
- **컴팩트 1줄 뷰**: 30px 높이의 슬림한 노드로 수십 대의 호스트를 스크롤 부담 없이 한눈에 관리합니다.
- **실시간 검색**: 이름, IP 주소, 그룹명, 메모 내용으로 즉시 필터링되며 매칭된 그룹이 자동 펼침됩니다.
- **호스트 메모**: 호스트마다 여러 줄 메모를 적어 두면 목록에서 마우스를 올려 볼 수 있고, 백업에도 함께 담깁니다. 메모는 암호화되지 않으며(백업 파일에서 암호화되는 것은 비밀번호뿐) 비밀번호는 적지 마세요.
- **우클릭 컨텍스트 메뉴**: 그룹 및 호스트 우클릭을 통해 세션 연결/해제, 프로필 수정, 복제, 즉시 추가, 삭제를 손쉽게 수행합니다.

### 4. 🪟 스마트 사이징 & 접이식 독(Dock) 사이드바
- 사이드바를 접거나(`◀`, `☰`) 창 크기를 변경해도 **스마트 사이징(SmartSizing)**이 원격 화면을 자동으로 리스케일링하여 잘림 없이 100% 한눈에 볼 수 있습니다.

### 5. 🚀 백그라운드 리소스 스로틀링 & 메모리 최적화
- **Win32 `SW_HIDE` 하드웨어 페인팅 억제**: 보이지 않는 백그라운드 세션의 GDI/DirectX 비트맵 드로우 콜을 완전히 중단하여 CPU/GPU 부담을 0%로 차단합니다.
- **스마트 프로세스 메모리 트림**: 주기적인 Working Set 최적화로 10개 이상의 세션을 하루 종일 유지해도 메모리 누수가 없습니다.

### 6. 🔒 강력한 비밀번호 보안 (Windows DPAPI)
- 저장된 모든 RDP 비밀번호는 Windows Data Protection API(DPAPI)를 통해 현재 사용자 계정 전용 암호화 키로 로컬에 안전하게 보관됩니다.

### 7. 🎨 모던 다크 테마 커스텀 UI
- `WindowChrome` 기반의 통일된 다크 타이틀바, 다크 모달 대화상자(`CustomMessageBox`, `HostEditDialog`, `SettingsDialog`, `HelpDialog`)가 적용되어 있습니다.

### 8. 📡 라이브 원격 제어 (원격 도구)
RDP는 원격 PC에 별도 세션을 만들어 실제 모니터 화면을 잠급니다. **라이브** 연결은 원격 PC에 설치한 **원격 도구**를 통해 그 PC 앞의 사람과 **같은 화면을 보면서** 제어합니다.
- **화면**: H.264(가능하면) 또는 JPEG, 화질 3단계, 멀티 모니터 전환, 창에 맞춤/원본 크기
- **제어**: 마우스·키보드(한/영 포함), **로그인·잠금 화면과 UAC 창**, Ctrl+Alt+Del
- **읽기 모드**: 화면 위쪽 가장자리(또는 가운데 손잡이)에 마우스를 올리면 나오는 도구 모음에서 켜고 끕니다. 켜 두면 화면만 보고 마우스·키보드·클립보드·파일을 원격 PC로 보내지 않습니다 (호스트마다 기억)
- **소리**: 원격 PC의 소리 듣기 (보고 있는 세션만 재생, 툴바에서 끄기)
- **설정 기억**: 도구 모음에서 바꾼 읽기 모드·화질·압축·크기·소리·모니터는 호스트마다 저장되어, 앱을 다시 시작해도 다음 연결 때 그대로 적용됩니다
- **클립보드**: 텍스트 양방향, 파일·폴더와 **이미지**(캡처 등)는 **Ctrl+C / Ctrl+V** 로 양방향 복사 (이미지는 PNG 32 MB·4천만 화소까지)
- **보안**: TLS 암호화 + 첫 접속 때 인증서 지문 저장(이후 다르면 거부), 원격 PC의 **관리자 Windows 계정**으로만 접속, 로그인 5회 실패 시 1분 차단
- **원격 PC 표시**: 화면 위쪽에 "원격 제어 중 · 접속 PC" 배너 (보는 쪽 화면에는 나타나지 않음)

**설치와 업데이트**
1. 원격 PC에 RDP로 접속한 뒤, 설정 → **원격 도구 설치 폴더 열기**의 `RemoteSwitcherAgent_Setup.exe`를 원격 PC에 복사해 설치합니다 (Windows 서비스로 등록, 방화벽은 Tailscale·로컬 서브넷의 TCP 47321만 허용).
2. 호스트 편집에서 연결 방식을 **라이브**로 바꾸거나, 호스트 우클릭 → **라이브로 열기**.
3. 이후에는 앱만 업데이트하면, 라이브로 연결할 때 앱에 들어 있는 원격 도구로 **자동 업데이트**됩니다.

---

## ⌨️ 단축키 안내 (Shortcuts)

Windows 키, Alt+Tab 등 원격지로 보내는 키를 방해하지 않도록 앱 전역 단축키는 `F11` 하나만 사용합니다. 세션 전환과 사이드바 접기는 사이드바를 마우스로 조작합니다.

| 단축키 | 동작 설명 |
| :--- | :--- |
| **`F11`** | **전체화면 모드 토글** (타이틀바 숨김) |
| **`Tab`** | 호스트 추가/수정 창에서 항목 이동 시 **기존 텍스트 자동 전체 선택** |
| **`Enter`** | 호스트 추가/수정 창 및 알림 팝업에서 **즉시 저장/확인** |
| **`Esc`** | 팝업 다이얼로그 즉시 닫기/취소 |

---

## 🏗️ 시스템 아키텍처 (Architecture)

솔루션은 관심사 분리(SoC) 원칙에 따라 4개의 모듈로 깔끔하게 구성되어 있습니다.

```
RemoteSwitcher/
├── src/
│   ├── RemoteSwitcher.Core/      # 호스트 모델, DPAPI 보안 서비스, JSON 저장소
│   ├── RemoteSwitcher.Native/    # Win32 P/Invoke, 저수준 전역 키보드 훅(WH_KEYBOARD_LL)
│   ├── RemoteSwitcher.Protocol/  # 라이브 연결 메시지·프레이밍, 화면 압축(JPEG/H.264), Opus 소리, 접속 클라이언트
│   ├── RemoteSwitcher.Agent/     # 원격 도구 (서비스 / 헬퍼 / 콘솔 모드 단일 실행 파일)
│   └── RemoteSwitcher.App/       # WPF GUI, RdpSessionHost·LiveSessionHost, SessionManager, 다크 뷰
├── tests/
│   ├── RemoteSwitcher.Core.Tests/# Core 단위 테스트 (xUnit)
│   └── RemoteSwitcher.Live.Tests/# 프로토콜·원격 도구·코덱 테스트 (실제 헬퍼 실행 포함)
├── installer/
│   ├── RemoteSwitcher.wxs        # 앱 설치 프로그램 (사용자 단위 WiX MSI, 원격 도구 설치 파일을 agent\ 폴더에 포함)
│   ├── build-msi.ps1             # 게시 → 파일 목록 생성(harvest.ps1) → MSI·.sha256
│   └── agent_installer.nsi       # 원격 도구 설치 프로그램 (서비스·방화벽·Ctrl+Alt+Del 정책)
├── .github/workflows/release.yml # 시험 → MSI → 설치·실행·제거 확인 → (릴리스 저장소 태그에서만) Release 게시
├── Directory.Build.props         # 버전 원본 (앱·원격 도구 공통)
├── build_installer.bat           # build-msi.ps1을 부르는 래퍼
└── RemoteSwitcher.sln
```

---

## 🚀 시작하기 (Getting Started)

### 요구 사양
- **OS**: Windows 10 / 11 (x64)
- **런타임**: 따로 설치할 필요 없음 (설치 파일에 .NET 런타임 포함). 소스에서 바로 실행할 때만 .NET 8.0 SDK 필요
- **컴파일러/도구** (개발 시): .NET 8.0 SDK, Visual Studio 2022 또는 VS Code, NSIS v3.x (WiX 4.0.6은 빌드 스크립트가 자동 설치)

### 설치와 업데이트 (1.4.0부터)
- 설치 파일 `RemoteSwitcher-Setup-<버전>.msi`를 실행합니다. 관리자 권한 없이 `%LOCALAPPDATA%\Programs\RemoteSwitcher`에 설치되고 시작 메뉴·바탕 화면 바로 가기가 생깁니다.
- 서명하지 않은 설치 파일이라 Windows SmartScreen이 "Windows의 PC 보호" 경고를 띄울 수 있습니다. **추가 정보 → 실행**을 누르면 설치됩니다. 받은 파일이 맞는지는 함께 올린 `.msi.sha256`의 값과 `Get-FileHash`로 비교해 확인할 수 있습니다.
- **1.3.x에서 옮길 때**: 예전 판(관리자 설치)을 먼저 **설정 → 앱 → 설치된 앱**에서 제거한 뒤 MSI를 설치하세요. 예전 판이 있으면 MSI가 설치를 멈추고 안내합니다. 호스트 목록과 설정(`%APPDATA%\RemoteSwitcher`)은 그대로 남습니다.
- **자동 업데이트**: 앱이 하루 한 번 GitHub에서 새 버전을 확인해 받아 둡니다. 제목 표시줄의 **새 버전** 알림에서 [지금 업데이트]·[앱을 닫을 때 설치]·[나중에]를 고를 수 있습니다. 열린 원격 연결이 있으면 끊긴다는 경고가 함께 나옵니다. 설정 → **업데이트**에서 방식(알림 후 설치·자동 설치·확인 안 함)을 바꿀 수 있습니다.
- 앱이 인터넷으로 보내는 것은 업데이트 확인·다운로드 요청(GitHub)뿐입니다. 인터넷이 없으면 조용히 건너뜁니다.

### 실행 및 디버그
```powershell
# 저장소 복제 후 프로젝트 폴더로 이동
cd RemoteSwitcher

# 테스트 실행
dotnet test

# 앱 바로 실행
dotnet run --project src/RemoteSwitcher.App/RemoteSwitcher.App.csproj
```

---

## 📦 인스톨러 생성 (Build Installer)

`installer\build-msi.ps1`(또는 래퍼 `build_installer.bat`)로 사용자 단위 MSI를 만듭니다. 버전은 `Directory.Build.props`가 원본입니다.

```cmd
# Directory.Build.props의 버전으로 생성
build_installer.bat

# 버전을 지정해 생성 (시험용 낮은 버전 등)
build_installer.bat 1.3.90
```

- 출력 파일: `dist\RemoteSwitcher-Setup-<버전>.msi`와 `.msi.sha256`. 원격 도구 설치 파일(런타임 포함 단일 파일)은 앱 안의 `agent\` 폴더에 들어 있어 따로 배포하지 않습니다 (앱 설정 → **원격 도구 설치 폴더 열기**).
- `dist`의 다른 버전 파일은 지우지 않습니다.
- 배포는 `.github/workflows/release.yml`이 합니다. 릴리스 저장소에서 `v<버전>` 태그를 올렸을 때만 GitHub Release를 게시하고, 개발 저장소에서는 빌드·설치 확인·artifact까지만 합니다.

---

## 📄 라이선스 (License)

본 프로젝트는 [MIT License](LICENSE) 하에 배포됩니다.
