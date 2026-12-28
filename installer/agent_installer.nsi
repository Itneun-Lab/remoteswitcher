; RemoteSwitcher Agent (live remote control) NSIS installer
; Installs RemoteSwitcher.Agent.exe as a Windows service on the PC to be controlled.

Unicode True
SetCompressor /SOLID lzma

!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"

!ifndef PRODUCT_VERSION
  !define PRODUCT_VERSION "1.0.0"
!endif

!define PRODUCT_NAME "RemoteSwitcherAgent"
!define PRODUCT_DISPLAY "RemoteSwitcher 원격 도구"
!define PRODUCT_PUBLISHER "RemoteSwitcher"
!define PRODUCT_EXE "RemoteSwitcher.Agent.exe"
!define SERVICE_NAME "RemoteSwitcherAgent"
!define AGENT_PORT "47321"
!define FIREWALL_RULE "RemoteSwitcher Agent"
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${PRODUCT_NAME}"
!define SAS_KEY "SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System"

!ifndef PUBLISH_DIR
  !define PUBLISH_DIR "..\publish\agent"
!endif

!ifndef OUTPUT_DIR
  !define OUTPUT_DIR "..\dist"
!endif

Name "${PRODUCT_DISPLAY} v${PRODUCT_VERSION}"
OutFile "${OUTPUT_DIR}\${PRODUCT_NAME}_v${PRODUCT_VERSION}_Setup.exe"
InstallDir "$PROGRAMFILES64\${PRODUCT_NAME}"
RequestExecutionLevel admin

VIProductVersion "${PRODUCT_VERSION}.0"
VIAddVersionKey "ProductName" "${PRODUCT_DISPLAY}"
VIAddVersionKey "CompanyName" "${PRODUCT_PUBLISHER}"
VIAddVersionKey "LegalCopyright" "Copyright (C) 2026 ${PRODUCT_PUBLISHER}"
VIAddVersionKey "FileDescription" "${PRODUCT_DISPLAY} Setup"
VIAddVersionKey "FileVersion" "${PRODUCT_VERSION}.0"
VIAddVersionKey "ProductVersion" "${PRODUCT_VERSION}.0"

!define MUI_ABORTWARNING
!define MUI_ICON "app.ico"
!define MUI_UNICON "app.ico"

!define MUI_WELCOMEPAGE_TEXT "이 PC에 RemoteSwitcher 원격 도구를 설치합니다.$\r$\n$\r$\n설치하면 Windows 서비스로 항상 실행되며, RemoteSwitcher 앱에서 '라이브' 방식으로 이 PC의 실제 화면을 보고 제어할 수 있습니다 (로그인 화면·UAC 포함).$\r$\n$\r$\n접속에는 이 PC의 관리자(Administrators) Windows 계정이 필요합니다. 방화벽은 Tailscale(100.64.0.0/10)과 같은 네트워크(로컬 서브넷)에서 오는 접속만 허용합니다 (TCP ${AGENT_PORT})."
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_FUNCTION ShowFingerprint
!define MUI_FINISHPAGE_RUN_TEXT "인증서 지문 보기 (첫 접속 때 앱에 저장되는 값과 비교용)"
!define MUI_FINISHPAGE_RUN_NOTCHECKED
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "Korean"
!insertmacro MUI_LANGUAGE "English"

; Stops the service and every helper before files are replaced.
; - Recovery actions are cleared first: a forced kill counts as a crash, and the SCM would restart the
;   service 5 s later, in the middle of copying files ("file in use"). The install section restores them.
; - Waits (up to 20 s) until the service really reports STOPPED instead of a fixed sleep.
; - taskkill without /T: when the service itself runs this installer (automatic update), the installer is
;   its child process and must survive.
!macro StopAgent
  nsExec::Exec 'sc failure ${SERVICE_NAME} reset= 0 actions= ""'
  Pop $R8
  nsExec::Exec 'sc stop ${SERVICE_NAME}'
  Pop $R8
  StrCpy $R9 0
  ${Do}
    nsExec::Exec 'cmd /c sc query ${SERVICE_NAME} | findstr /C:"RUNNING" /C:"PENDING" >nul'
    Pop $R8
    ${If} $R8 != 0
      ${Break}
    ${EndIf}
    Sleep 500
    IntOp $R9 $R9 + 1
  ${LoopUntil} $R9 >= 40

  ; End every other copy (helpers, an open "fingerprint" window) and wait until the exe can be written
  StrCpy $R9 0
  ${Do}
    nsExec::Exec 'taskkill /F /IM "${PRODUCT_EXE}"'
    Pop $R8
    ${IfNot} ${FileExists} "$INSTDIR\${PRODUCT_EXE}"
      ${Break}
    ${EndIf}
    ClearErrors
    FileOpen $R7 "$INSTDIR\${PRODUCT_EXE}" a
    ${IfNot} ${Errors}
      FileClose $R7
      ${Break}
    ${EndIf}
    Sleep 500
    IntOp $R9 $R9 + 1
  ${LoopUntil} $R9 >= 20

  ; Still in use by something this installer cannot end: move it aside (Windows allows renaming a running
  ; exe) so the new one can be written; the old copy is deleted now or after the next restart
  ${If} ${FileExists} "$INSTDIR\${PRODUCT_EXE}"
    ClearErrors
    FileOpen $R7 "$INSTDIR\${PRODUCT_EXE}" a
    ${If} ${Errors}
      Delete "$INSTDIR\${PRODUCT_EXE}.old"
      Rename "$INSTDIR\${PRODUCT_EXE}" "$INSTDIR\${PRODUCT_EXE}.old"
      Delete /REBOOTOK "$INSTDIR\${PRODUCT_EXE}.old"
    ${Else}
      FileClose $R7
    ${EndIf}
  ${EndIf}
!macroend

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "64비트 Windows에서만 설치할 수 있습니다."
    Abort
  ${EndIf}
  SetRegView 64
FunctionEnd

; Runs from a temporary copy: a window left open must not lock the installed exe for the next update
Function ShowFingerprint
  CopyFiles /SILENT "$INSTDIR\${PRODUCT_EXE}" "$TEMP\RemoteSwitcherAgent-fingerprint.exe"
  Exec '"$TEMP\RemoteSwitcherAgent-fingerprint.exe" fingerprint'
FunctionEnd

Function un.onInit
  SetRegView 64
FunctionEnd

Section "Agent" SEC01
  !insertmacro StopAgent

  SetOutPath "$INSTDIR"
  SetOverwrite on
  File /r "${PUBLISH_DIR}\*.*"
  Delete "$INSTDIR\${PRODUCT_EXE}.old" ; left over from an earlier forced update, if no longer in use
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; Service (create, or update the path when reinstalling)
  nsExec::ExecToStack 'sc query ${SERVICE_NAME}'
  Pop $0
  Pop $1
  ${If} $0 == 0
    nsExec::Exec 'sc config ${SERVICE_NAME} binPath= "\"$INSTDIR\${PRODUCT_EXE}\" service" start= auto'
  ${Else}
    nsExec::Exec 'sc create ${SERVICE_NAME} binPath= "\"$INSTDIR\${PRODUCT_EXE}\" service" start= auto DisplayName= "${PRODUCT_DISPLAY}"'
  ${EndIf}
  nsExec::Exec 'sc description ${SERVICE_NAME} "RemoteSwitcher 앱에서 이 PC의 화면을 보고 제어할 수 있게 합니다."'
  nsExec::Exec 'sc failure ${SERVICE_NAME} reset= 86400 actions= restart/5000/restart/5000/restart/30000'
  ; Also when the start itself fails (the service stops with an error rather than crashing): the data folder is
  ; refused while something holds it in a state that cannot be made safe, which usually passes in a moment
  nsExec::Exec 'sc failureflag ${SERVICE_NAME} 1'

  ; Firewall: Tailscale (IPv4 CGNAT range and IPv6 ULA) and the local subnet only
  nsExec::Exec 'netsh advfirewall firewall delete rule name="${FIREWALL_RULE}"'
  nsExec::Exec 'netsh advfirewall firewall add rule name="${FIREWALL_RULE}" dir=in action=allow protocol=TCP localport=${AGENT_PORT} program="$INSTDIR\${PRODUCT_EXE}" remoteip=100.64.0.0/10,fd7a:115c:a1e0::/48,LocalSubnet profile=any'

  ; Allow services to send Ctrl+Alt+Del (SendSAS). Remember whether we changed it, to undo on uninstall.
  ClearErrors
  ReadRegDWORD $2 HKLM "${SAS_KEY}" "SoftwareSASGeneration"
  ${If} ${Errors}
    StrCpy $2 0
  ${EndIf}
  ${If} $2 == 0
    WriteRegDWORD HKLM "${SAS_KEY}" "SoftwareSASGeneration" 1
    WriteRegDWORD HKLM "Software\${PRODUCT_NAME}" "SasPolicyAdded" 1
  ${ElseIf} $2 == 2
    WriteRegDWORD HKLM "${SAS_KEY}" "SoftwareSASGeneration" 3
    WriteRegDWORD HKLM "Software\${PRODUCT_NAME}" "SasPolicyAdded" 2
  ${EndIf}

  nsExec::Exec 'sc start ${SERVICE_NAME}'

  WriteRegStr HKLM "Software\${PRODUCT_NAME}" "Install_Dir" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayName" "${PRODUCT_DISPLAY} v${PRODUCT_VERSION}"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayIcon" "$INSTDIR\${PRODUCT_EXE}"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "Publisher" "${PRODUCT_PUBLISHER}"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayVersion" "${PRODUCT_VERSION}"
  WriteRegDWORD HKLM "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTALL_KEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKLM "${UNINSTALL_KEY}" "EstimatedSize" "$0"
SectionEnd

Section "Uninstall"
  !insertmacro StopAgent
  nsExec::Exec 'sc delete ${SERVICE_NAME}'
  nsExec::Exec 'netsh advfirewall firewall delete rule name="${FIREWALL_RULE}"'

  ; Undo the Ctrl+Alt+Del policy only if this installer added it
  ClearErrors
  ReadRegDWORD $0 HKLM "Software\${PRODUCT_NAME}" "SasPolicyAdded"
  ${IfNot} ${Errors}
    ${If} $0 == 1
      DeleteRegValue HKLM "${SAS_KEY}" "SoftwareSASGeneration"
    ${ElseIf} $0 == 2
      WriteRegDWORD HKLM "${SAS_KEY}" "SoftwareSASGeneration" 2
    ${EndIf}
  ${EndIf}

  RMDir /r "$INSTDIR"
  ; Certificate, key and logs (ProgramData): a reinstall creates a new certificate (the app asks to reset the fingerprint)
  SetShellVarContext all
  RMDir /r "$APPDATA\${PRODUCT_NAME}"

  DeleteRegKey HKLM "${UNINSTALL_KEY}"
  DeleteRegKey HKLM "Software\${PRODUCT_NAME}"
SectionEnd
