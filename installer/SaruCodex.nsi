Unicode True
RequestExecutionLevel user
ManifestDPIAware True
SetCompressor /SOLID lzma
SetCompressorDictSize 32

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"

!ifndef APP_VERSION
  !error "APP_VERSION must be provided by scripts/package-installer.ps1"
!endif
!ifndef PAYLOAD_DIRECTORY
  !error "PAYLOAD_DIRECTORY is required"
!endif
!ifndef PACKAGE_OUTFILE
  !error "PACKAGE_OUTFILE is required"
!endif
!ifndef UNINSTALL_FILES
  !error "UNINSTALL_FILES is required"
!endif

Name "SaruCodex ${APP_VERSION}"
OutFile "${PACKAGE_OUTFILE}"
InstallDir "$LOCALAPPDATA\Programs\SaruCodex"
InstallDirRegKey HKCU "Software\SaruCodex" "InstallLocation"
BrandingText "SaruCodex"
ShowInstDetails show
ShowUninstDetails show
VIProductVersion "${APP_VERSION}.0"
VIAddVersionKey "ProductName" "SaruCodex"
VIAddVersionKey "FileDescription" "SaruCodex Windows x64 setup"
VIAddVersionKey "FileVersion" "${APP_VERSION}"
VIAddVersionKey "ProductVersion" "${APP_VERSION}"
VIAddVersionKey "LegalCopyright" "SaruCodex contributors"

!ifdef APP_ICON
  !define MUI_ICON "${APP_ICON}"
  !define MUI_UNICON "${APP_ICON}"
!endif
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\SaruCodex.exe"
!define MUI_FINISHPAGE_RUN_TEXT "SaruCodex を起動する"
!define MUI_FINISHPAGE_SHOWREADME ""
!define MUI_FINISHPAGE_SHOWREADME_TEXT "デスクトップにショートカットを作成する"
!define MUI_FINISHPAGE_SHOWREADME_FUNCTION CreateDesktopShortcut
!define MUI_FINISHPAGE_SHOWREADME_NOTCHECKED

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_UNPAGE_FINISH
!insertmacro MUI_LANGUAGE "Japanese"

Var WaitProcessId

!macro RequireStopped
  System::Call 'kernel32::OpenMutexW(i 0x00100000, i 0, w "Local\SaruCodex.InstallGuard") p .r0'
  ${If} $0 P<> 0
    System::Call 'kernel32::CloseHandle(p r0)'
    MessageBox MB_ICONEXCLAMATION|MB_OK "SaruCodex が起動しています。トレイの「SaruCodexを終了」から終了し、セットアップをやり直してください。既存の Codex は終了する必要がありません。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
!macroend

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP|MB_OK "このインストーラーは Windows x64 用です。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  SetShellVarContext current
  SetRegView 64
  ${GetParameters} $0
  ClearErrors
  ${GetOptions} $0 "/WAITPID=" $WaitProcessId
  ${IfNot} ${Errors}
    IntOp $1 $WaitProcessId + 0
    ${If} $1 <= 0
      MessageBox MB_ICONSTOP|MB_OK "更新元のプロセス情報が不正です。SaruCodex を終了してからセットアップを実行してください。" /SD IDOK
      SetErrorLevel 2
      Abort
    ${EndIf}
    System::Call 'kernel32::OpenProcess(i 0x00100000, i 0, i r1) p .r2 ?e'
    Pop $4
    ${If} $2 P<> 0
      System::Call 'kernel32::WaitForSingleObject(p r2, i 30000) i .r3'
      System::Call 'kernel32::CloseHandle(p r2)'
      ${If} $3 != 0
        MessageBox MB_ICONEXCLAMATION|MB_OK "SaruCodex の終了を30秒待ちましたが確認できませんでした。トレイから終了し、セットアップを再実行してください。" /SD IDOK
        SetErrorLevel 2
        Abort
      ${EndIf}
    ${Else}
      ${If} $4 != 87
        MessageBox MB_ICONEXCLAMATION|MB_OK "更新元の終了を確認できません。SaruCodex を終了し、セットアップを再実行してください。" /SD IDOK
        SetErrorLevel 2
        Abort
      ${EndIf}
    ${EndIf}
  ${EndIf}
  !insertmacro RequireStopped
FunctionEnd

Function un.onInit
  SetShellVarContext current
  SetRegView 64
  !insertmacro RequireStopped
FunctionEnd

Function CreateDesktopShortcut
  CreateShortcut "$DESKTOP\SaruCodex.lnk" "$INSTDIR\SaruCodex.exe" "" "$INSTDIR\SaruCodex.exe" 0
FunctionEnd

Section "SaruCodex" MainSection
  SectionIn RO
  !insertmacro RequireStopped
  SetOutPath "$INSTDIR"
  SetOverwrite on
  File /r /x "*.pdb" "${PAYLOAD_DIRECTORY}\*"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateDirectory "$SMPROGRAMS\SaruCodex"
  CreateShortcut "$SMPROGRAMS\SaruCodex\SaruCodex.lnk" "$INSTDIR\SaruCodex.exe" "" "$INSTDIR\SaruCodex.exe" 0
  CreateShortcut "$SMPROGRAMS\SaruCodex\アンインストール.lnk" "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "Software\SaruCodex" "InstallLocation" "$INSTDIR"
  ; Preserve an existing opt-in while moving from a portable copy or an older install directory.
  ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "SaruCodex"
  ${If} $0 != ""
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "SaruCodex" '$\"$INSTDIR\SaruCodex.exe$\" --background'
  ${EndIf}
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex" "DisplayName" "SaruCodex"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex" "Publisher" "sarulab-ou"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex" "DisplayIcon" "$INSTDIR\SaruCodex.exe"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex" "QuietUninstallString" '$\"$INSTDIR\Uninstall.exe$\" /S'
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex" "URLInfoAbout" "https://github.com/sarulab-ou/SaruCodex"
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex" "NoRepair" 1
SectionEnd

Section "Uninstall"
  !insertmacro RequireStopped
  ; Generated explicit file list: never recursively remove a user-selected directory.
  !include "${UNINSTALL_FILES}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$DESKTOP\SaruCodex.lnk"
  Delete "$SMPROGRAMS\SaruCodex\SaruCodex.lnk"
  Delete "$SMPROGRAMS\SaruCodex\アンインストール.lnk"
  RMDir "$SMPROGRAMS\SaruCodex"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex"
  DeleteRegKey HKCU "Software\SaruCodex"
  ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "SaruCodex"
  StrCmp $0 '$\"$INSTDIR\SaruCodex.exe$\" --background' 0 +2
    DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "SaruCodex"
  ; Preserve %LOCALAPPDATA%\SaruCodex settings. Codex data and URL registration are never touched.
SectionEnd
