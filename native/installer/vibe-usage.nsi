; Installer for the native (WinUI 3) Windows app, #93. Built by build.mjs next
; to this file, which passes the payload and the install manifest; behaviour,
; entry modes, exit codes and the manifest format are in native/README.md
; (「安装包」).
;
; It takes over the identity of the Tauri 0.7.x installer it replaces
; (src-tauri, NSIS template of tauri-cli 2.11.4): product name, install folder,
; uninstall registration, shortcuts and main program name stay the same, so an
; upgrade in place keeps settings, sign-in, credentials and the autostart
; entry, and Windows keeps treating it as the same program.
;
; Rules:
;   * Check before changing anything: the Windows version first, then the new
;     files are unpacked next to the old ones (staging folder) and verified,
;     and only then is the running app ended and the old files replaced.
;   * End only processes started from this installation's own files (by full
;     path), never by file name: the release and the external-test build ship
;     the same program name.
;   * Delete only files listed in a manifest (ours, or the Tauri 0.7.x layout),
;     only inside the installation folder; never user data.
;   * No network access.

Unicode true
ManifestDPIAware true
RequestExecutionLevel user
; CI-only test builds pass FAST_COMPRESSION; what ships is LZMA.
!ifdef FAST_COMPRESSION
  SetCompressor /SOLID zlib
!else
  SetCompressor /SOLID lzma
  SetCompressorDictSize 64
!endif
ShowInstDetails nevershow
ShowUninstDetails nevershow

!macro VU_REQUIRE _name
  !ifndef ${_name}
    !error "build.mjs passes -D${_name}=..."
  !endif
!macroend
!insertmacro VU_REQUIRE VERSION
!insertmacro VU_REQUIRE PRODUCT
!insertmacro VU_REQUIRE KIND
!insertmacro VU_REQUIRE PAYLOAD
!insertmacro VU_REQUIRE OUTFILE
!insertmacro VU_REQUIRE ESTIMATED_KB
!insertmacro VU_REQUIRE ICON

; Windows App SDK minimum (Windows 10 1809). Test builds raise it to exercise
; the refusal path on the CI runner.
!ifndef MIN_BUILD
  !define MIN_BUILD 17763
!endif

; IDENTIFIER names the app's data folders under %APPDATA% and %LOCALAPPDATA%
; (as in the Tauri builds), removed only when the user ticks the box when
; uninstalling.
!if "${KIND}" == "release"
  !define LOGNAME "VibeUsage-Setup.log"
  !define SETUP_MUTEX "VibeUsage.Setup"
  !define IDENTIFIER "ai.vibecafe.vibe-usage.windows"
  !define TRAY_CLASS "VibeUsage.Native.TrayHost"
!else if "${KIND}" == "external-test"
  !define LOGNAME "VibeUsage-Test-Setup.log"
  !define SETUP_MUTEX "VibeUsage.Test.Setup"
  !define IDENTIFIER "ai.vibecafe.vibe-usage.windows.external-test"
  !define TRAY_CLASS "VibeUsage.Test.Native.TrayHost"
!else
  !error "KIND is release or external-test"
!endif

!define MAINEXE "vibe-usage-app.exe"
!define WM_QUIT_REQUEST 0x8003 ; WM_APP + 3 in TrayIcon.cs
!define MANUFACTURER "vibecafe"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${PRODUCT}"
!define MANUPRODUCTKEY "Software\${MANUFACTURER}\${PRODUCT}"
!define RUNKEY "Software\Microsoft\Windows\CurrentVersion\Run"
!define MANIFEST "install-manifest.txt"
!define STAGING ".install-staging"

Name "${PRODUCT}"
OutFile "${OUTFILE}"
InstallDir "$LOCALAPPDATA\${PRODUCT}"
InstallDirRegKey HKCU "${MANUPRODUCTKEY}" ""
BrandingText "${PRODUCT} ${VERSION}"

!include MUI2.nsh
!include LogicLib.nsh
!include FileFunc.nsh
!include WordFunc.nsh
!include WinVer.nsh
!include x64.nsh

Var VuPassive      ; 1: /P, or a no-argument run taken over
Var VuUpdate       ; 1: /UPDATE: no new shortcuts
Var VuRelaunch     ; 1: /R: start the app after a passive or silent install
Var VuNoShortcuts  ; 1: /NS
Var VuTakeover     ; 1: no arguments and an older copy registered
Var VuArgs
Var VuRegistered
Var VuRegVersion
Var VuCompare      ; ${VersionCompare} this, registered: 0 same, 1 newer, 2 older
Var VuMode
Var VuWelcomeText
Var VuStage
Var VuLogFh
Var VuList
Var VuFh
Var VuLine
Var VuEntry
Var VuCb
Var VuStop
Var VuChar
Var VuIdx
Var VuDir
Var VuTarget
Var VuKill
Var VuHits
Var VuEnded
Var VuMissing
Var VuBusy
Var VuBusyError
Var VuFailed
Var VuFailCode
Var VuPlan
Var VuPlanFh
Var VuCarry
Var VuCarryFh
Var VuMoved
Var VuTry
Var VuReboot
Var VuAppHits
Var VuWait
Var VuBack
Var VuPhase
Var VuFailText
Var VuNeedMb
Var VuUnpackError
Var VuDeleteData
Var VuDeleteDataBox

!define VU_LOG "!insertmacro VU_LOG"
!macro VU_LOG _text
  ${If} $VuLogFh != ""
    FileWrite $VuLogFh "${_text}$\r$\n"
  ${EndIf}
!macroend

; ---------------------------------------------------------------------------
; Pages
; ---------------------------------------------------------------------------
!define MUI_ICON "${ICON}"
!define MUI_UNICON "${ICON}"
!define MUI_ABORTWARNING
!define MUI_CUSTOMFUNCTION_ABORT VU_OnAbort

!define MUI_PAGE_CUSTOMFUNCTION_PRE VU_PreWelcome
!define MUI_WELCOMEPAGE_TEXT "$VuWelcomeText"
!insertmacro MUI_PAGE_WELCOME

!define MUI_PAGE_CUSTOMFUNCTION_PRE VU_PreDirectory
!insertmacro MUI_PAGE_DIRECTORY

!insertmacro MUI_PAGE_INSTFILES

!define MUI_PAGE_CUSTOMFUNCTION_PRE VU_PreFinish
!define MUI_PAGE_CUSTOMFUNCTION_SHOW VU_ShowFinish
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_FUNCTION VU_RunApp
!define MUI_FINISHPAGE_SHOWREADME
!define MUI_FINISHPAGE_SHOWREADME_TEXT "$(VU_DESKTOP_SHORTCUT)"
!define MUI_FINISHPAGE_SHOWREADME_FUNCTION VU_DesktopShortcut
!insertmacro MUI_PAGE_FINISH

; As the Tauri uninstaller: a box on the confirm page, unticked, to delete
; the app's settings and local data too (never in a silent uninstall).
!define MUI_PAGE_CUSTOMFUNCTION_SHOW un.VU_ConfirmShow
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE un.VU_ConfirmLeave
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

; Same languages and order as the Tauri installer: Simplified Chinese unless
; the system's display language is English.
!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "English"

LangString VU_WELCOME_FIRST ${LANG_SIMPCHINESE} "将安装 $(^NameDA) ${VERSION}。"
LangString VU_WELCOME_FIRST ${LANG_ENGLISH} "This will install $(^NameDA) ${VERSION}."
LangString VU_WELCOME_UPGRADE ${LANG_SIMPCHINESE} "将把 $(^NameDA) $VuRegVersion 更新到 ${VERSION}，设置和登录都保留。"
LangString VU_WELCOME_UPGRADE ${LANG_ENGLISH} "This will update $(^NameDA) $VuRegVersion to ${VERSION}. Settings and sign-in are kept."
LangString VU_WELCOME_REPAIR ${LANG_SIMPCHINESE} "已装的就是 ${VERSION}。继续会重装一遍，设置和登录都保留。"
LangString VU_WELCOME_REPAIR ${LANG_ENGLISH} "${VERSION} is already installed. Continue to reinstall it; settings and sign-in are kept."
LangString VU_WELCOME_DOWNGRADE ${LANG_SIMPCHINESE} "已装的 $VuRegVersion 比这个安装包新。继续会换成 ${VERSION}，设置和登录都保留。"
LangString VU_WELCOME_DOWNGRADE ${LANG_ENGLISH} "The installed $VuRegVersion is newer than this installer. Continue to replace it with ${VERSION}; settings and sign-in are kept."
LangString VU_RUNNING ${LANG_SIMPCHINESE} "$(^NameDA) 正在运行，继续安装会先关闭它。"
LangString VU_RUNNING ${LANG_ENGLISH} "$(^NameDA) is running. Continuing will close it first."
LangString VU_TOO_OLD ${LANG_SIMPCHINESE} "$(^NameDA) ${VERSION} 需要 Windows 10 1809 或更高版本（64 位）。"
LangString VU_TOO_OLD ${LANG_ENGLISH} "$(^NameDA) ${VERSION} requires 64-bit Windows 10 version 1809 or later."
LangString VU_TOO_OLD_KEPT ${LANG_SIMPCHINESE} "$(^NameDA) ${VERSION} 需要 Windows 10 1809 或更高版本（64 位）。已装的版本可以继续用。"
LangString VU_TOO_OLD_KEPT ${LANG_ENGLISH} "$(^NameDA) ${VERSION} requires 64-bit Windows 10 version 1809 or later. The installed version keeps working."
LangString VU_IN_USE ${LANG_SIMPCHINESE} "文件被占用，暂时无法更新：$\r$\n$VuBusy$\r$\n$\r$\n关掉占用它的程序后重试。"
LangString VU_IN_USE ${LANG_ENGLISH} "A file is in use and can't be updated yet:$\r$\n$VuBusy$\r$\n$\r$\nClose the program using it and retry."
LangString VU_WRITE_FAILED ${LANG_SIMPCHINESE} "安装没完成，这个文件没能写入：$\r$\n$VuFailed$\r$\n$\r$\n可以重试，或稍后再运行一次安装包。"
LangString VU_WRITE_FAILED ${LANG_ENGLISH} "Setup didn't finish; this file couldn't be written:$\r$\n$VuFailed$\r$\n$\r$\nRetry, or run the installer again later."
LangString VU_UNPACK_FAILED ${LANG_SIMPCHINESE} "安装包没能完整解压，没有做任何改动。"
LangString VU_UNPACK_FAILED ${LANG_ENGLISH} "The installer couldn't unpack all files. Nothing was changed."
LangString VU_NO_SPACE ${LANG_SIMPCHINESE} "磁盘空间不够，需要约 $VuNeedMb MB。没有做任何改动。"
LangString VU_NO_SPACE ${LANG_ENGLISH} "Not enough disk space; about $VuNeedMb MB is needed. Nothing was changed."
LangString VU_ANOTHER ${LANG_SIMPCHINESE} "另一个 $(^NameDA) 安装程序正在运行。"
LangString VU_ANOTHER ${LANG_ENGLISH} "Another $(^NameDA) setup is running."
LangString VU_DESKTOP_SHORTCUT ${LANG_SIMPCHINESE} "创建桌面快捷方式"
LangString VU_DESKTOP_SHORTCUT ${LANG_ENGLISH} "Create a desktop shortcut"
LangString VU_DELETE_DATA ${LANG_SIMPCHINESE} "同时删除设置和本地数据"
LangString VU_DELETE_DATA ${LANG_ENGLISH} "Also delete settings and local data"

VIProductVersion "${VERSION}.0"
VIFileVersion "${VERSION}.0"
VIAddVersionKey /LANG=${LANG_ENGLISH} "ProductName" "${PRODUCT}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "FileDescription" "${PRODUCT} Setup"
VIAddVersionKey /LANG=${LANG_ENGLISH} "CompanyName" "${MANUFACTURER}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "FileVersion" "${VERSION}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "ProductVersion" "${VERSION}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "LegalCopyright" "Vibe Café"

; ---------------------------------------------------------------------------
; Shared by the installer and the uninstaller
; ---------------------------------------------------------------------------
!macro VU_SHARED UN

; Appends to %TEMP%\${LOGNAME} (paths, versions, modes; no user data).
Function ${UN}VU_OpenLog
  StrCpy $VuLogFh ""
  ClearErrors
  FileOpen $0 "$TEMP\${LOGNAME}" a
  ${If} ${Errors}
    Return
  ${EndIf}
  FileSeek $0 0 END $1
  ${If} $1 > 1048576
    FileClose $0
    FileOpen $0 "$TEMP\${LOGNAME}" w
  ${EndIf}
  StrCpy $VuLogFh $0
  System::Call '*(&i2, &i2, &i2, &i2, &i2, &i2, &i2, &i2) p .r1'
  System::Call 'kernel32::GetLocalTime(p r1)'
  System::Call '*$1(&i2 .r2, &i2 .r3, &i2, &i2 .r4, &i2 .r5, &i2 .r6, &i2 .r7, &i2)'
  System::Free $1
  System::Call 'kernel32::GetCurrentProcessId() i .r1'
  ${VU_LOG} "----- $2-$3-$4 $5:$6:$7 pid $1"
FunctionEnd

; $1 is the open process handle whose image matched $VuTarget, $7 its PID.
; Return the wait result in $0. A single 8 s grace period covers startup,
; delivery and backend shutdown (up to 5 s, with the tray already removed).
Function ${UN}VU_RequestQuit
  Push $R0
  ${ForEach} $R0 80 1 - 1
    FindWindow $0 "${TRAY_CLASS}"
    ${If} $0 <> 0
      System::Call 'user32::GetWindowThreadProcessId(p r0, *i .r2)'
      ${If} $2 = $7
        System::Call 'user32::PostMessageW(p r0, i ${WM_QUIT_REQUEST}, p 0, p 0) i .r2'
        ${If} $2 <> 0
          ${VU_LOG} "requested quit from pid $7"
          IntOp $2 $R0 * 100
          System::Call 'kernel32::WaitForSingleObject(p r1, i r2) i .r0'
          ${If} $0 = 258
            ${VU_LOG} "quit timed out for pid $7"
          ${EndIf}
          ${ExitFor}
        ${EndIf}
      ${EndIf}
    ${EndIf}
    System::Call 'kernel32::WaitForSingleObject(p r1, i 100) i .r0'
    ${If} $0 = 0
      ${ExitFor}
    ${EndIf}
  ${Next}
  Pop $R0
FunctionEnd

; $VuKill 2 is the main app. A leftover bundled Node has no tray protocol.
Function ${UN}VU_EndMatchedProcess
  ${If} $VuKill == 2
    Call ${UN}VU_RequestQuit
    ${If} $0 = 0
      ${VU_LOG} "pid $7 exited before forced termination"
      Return
    ${EndIf}
  ${EndIf}
  System::Call 'kernel32::TerminateProcess(p r1, i 1) i .r2'
  System::Call 'kernel32::WaitForSingleObject(p r1, i 5000) i .r0'
  ${VU_LOG} "ended pid $7 ($VuTarget): terminate $2, wait $0"
FunctionEnd

; $VuTarget: full path of a program. $VuKill 0 counts matching processes,
; 1 ends them, 2 requests a normal app exit first. Result in $VuHits.
Function ${UN}VU_FindProcesses
  Push $0
  Push $1
  Push $2
  Push $3
  Push $4
  Push $5
  Push $6
  Push $7
  StrCpy $VuHits 0
  StrCpy $0 $VuTarget
  System::Call 'kernel32::GetLongPathNameW(w r0, w .r1, i ${NSIS_MAX_STRLEN}) i .r2'
  ${If} $2 <> 0
    StrCpy $VuTarget $1
  ${EndIf}
  ${If} $VuKill != 0
    StrCpy $3 0x00101001 ; PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE
  ${Else}
    StrCpy $3 0x00001000 ; PROCESS_QUERY_LIMITED_INFORMATION
  ${EndIf}
  System::Alloc 32768
  Pop $4
  System::Call 'kernel32::K32EnumProcesses(p r4, i 32768, *i .r5) i .r2'
  ${If} $2 = 0
    ${VU_LOG} "EnumProcesses failed"
  ${Else}
    IntOp $5 $5 / 4
    StrCpy $6 0
    ${While} $6 < $5
      IntOp $7 $6 * 4
      IntOp $7 $7 + $4
      System::Call '*$7(i .r7)'
      ${If} $7 <> 0
        System::Call 'kernel32::OpenProcess(i r3, i 0, i r7) p .r1'
        ${If} $1 <> 0
          System::Call 'kernel32::QueryFullProcessImageNameW(p r1, i 0, w .r0, *i ${NSIS_MAX_STRLEN}) i .r2'
          ${If} $2 <> 0
            Push $1
            System::Call 'kernel32::GetLongPathNameW(w r0, w .r1, i ${NSIS_MAX_STRLEN}) i .r2'
            ${If} $2 <> 0
              StrCpy $0 $1
            ${EndIf}
            Pop $1
            ${If} $0 == $VuTarget
              IntOp $VuHits $VuHits + 1
              ${If} $VuKill != 0
                Call ${UN}VU_EndMatchedProcess
              ${EndIf}
            ${EndIf}
          ${EndIf}
          System::Call 'kernel32::CloseHandle(p r1)'
        ${EndIf}
      ${EndIf}
      IntOp $6 $6 + 1
    ${EndWhile}
  ${EndIf}
  System::Free $4
  Pop $7
  Pop $6
  Pop $5
  Pop $4
  Pop $3
  Pop $2
  Pop $1
  Pop $0
FunctionEnd

; Ends the app and the bundled Node started from this installation.
; $VuEnded counts every app process this run has ended; it only grows, so
; a retry that finds nothing left still knows the app has to come back.
Function ${UN}VU_StopApp
  StrCpy $VuKill 2
  StrCpy $VuTarget "$INSTDIR\${MAINEXE}"
  Call ${UN}VU_FindProcesses
  StrCpy $VuAppHits $VuHits
  IntOp $VuEnded $VuEnded + $VuHits
  StrCpy $VuKill 1
  StrCpy $VuTarget "$INSTDIR\node\node.exe"
  Call ${UN}VU_FindProcesses
  ${VU_LOG} "stop: app $VuAppHits, node $VuHits"
FunctionEnd

; $VuLine -> $VuEntry: one manifest line, trimmed. "" for blank lines,
; comments and anything that could point outside the installation folder.
Function ${UN}VU_CleanLine
  StrCpy $VuEntry $VuLine
  ${Do}
    StrCpy $VuChar $VuEntry 1 -1
    ${If} $VuChar == "$\r"
    ${OrIf} $VuChar == "$\n"
      StrCpy $VuEntry $VuEntry -1
    ${Else}
      ${Break}
    ${EndIf}
  ${Loop}
  StrCpy $VuChar $VuEntry 1
  ${If} $VuChar == "#"
  ${OrIf} $VuChar == "\"
  ${OrIf} $VuChar == "/"
    StrCpy $VuEntry ""
  ${EndIf}
  StrCpy $VuIdx 0
  ${Do}
    StrCpy $VuChar $VuEntry 2 $VuIdx
    ${If} $VuChar == ""
      ${Break}
    ${EndIf}
    StrCpy $VuChar $VuChar 1
    ${If} $VuChar == ":"
      StrCpy $VuEntry ""
      ${Break}
    ${EndIf}
    StrCpy $VuChar $VuEntry 2 $VuIdx
    ${If} $VuChar == ".."
      StrCpy $VuEntry ""
      ${Break}
    ${EndIf}
    IntOp $VuIdx $VuIdx + 1
  ${Loop}
FunctionEnd

; Calls the function at $VuCb with $VuEntry set, for every entry of the
; manifest file $VuList, until the callback sets $VuStop to 1.
Function ${UN}VU_ForEach
  StrCpy $VuStop 0
  ClearErrors
  FileOpen $VuFh "$VuList" r
  ${If} ${Errors}
    Return
  ${EndIf}
  ${Do}
    ClearErrors
    FileRead $VuFh $VuLine
    ${If} ${Errors}
      ${Break}
    ${EndIf}
    Call ${UN}VU_CleanLine
    ${If} $VuEntry != ""
      Call $VuCb
      ${If} $VuStop == 1
        ${Break}
      ${EndIf}
    ${EndIf}
  ${Loop}
  FileClose $VuFh
FunctionEnd

; $VuDir: a relative path; drops its last component ("" when none is left).
Function ${UN}VU_ParentDir
  StrLen $VuIdx $VuDir
  ${Do}
    IntOp $VuIdx $VuIdx - 1
    ${If} $VuIdx < 0
      StrCpy $VuDir ""
      ${Break}
    ${EndIf}
    StrCpy $VuChar $VuDir 1 $VuIdx
    ${If} $VuChar == "\"
      StrCpy $VuDir $VuDir $VuIdx
      ${Break}
    ${EndIf}
  ${Loop}
FunctionEnd

; Removes the folders above $VuEntry that are now empty (never $INSTDIR).
Function ${UN}VU_RemoveEmptyParents
  StrCpy $VuDir $VuEntry
  ${Do}
    Call ${UN}VU_ParentDir
    ${If} $VuDir == ""
      ${Break}
    ${EndIf}
    ClearErrors
    RMDir "$INSTDIR\$VuDir"
    ${If} ${Errors}
      ${Break}
    ${EndIf}
  ${Loop}
  ClearErrors
FunctionEnd

; The Tauri 0.7.x layout, for an installation that has no manifest yet.
; (0.7.2 and earlier also had cli\, handled separately.)
Function ${UN}VU_WriteTauriList
  StrCpy $VuList "$PLUGINSDIR\tauri-0.7.txt"
  FileOpen $0 "$VuList" w
  FileWrite $0 "vibe-usage-app.exe$\r$\n"
  FileWrite $0 "cli-bootstrap.mjs$\r$\n"
  FileWrite $0 "THIRD_PARTY_NOTICES.md$\r$\n"
  FileWrite $0 "node\node.exe$\r$\n"
  FileClose $0
FunctionEnd

!macroend

!insertmacro VU_SHARED ""
!insertmacro VU_SHARED "un."

; ---------------------------------------------------------------------------
; Installer
; ---------------------------------------------------------------------------
Function .onInit
  SetShellVarContext current
  InitPluginsDir
  Call VU_OpenLog
  ${GetParameters} $VuArgs
  ${VU_LOG} "${PRODUCT} ${VERSION} setup, arguments [$VuArgs]"

  StrCpy $VuPassive 0
  StrCpy $VuUpdate 0
  StrCpy $VuRelaunch 0
  StrCpy $VuNoShortcuts 0
  StrCpy $VuTakeover 0
  StrCpy $VuEnded 0
  StrCpy $VuPhase ""
  StrCpy $VuFailText ""
  ClearErrors
  ${GetOptions} $VuArgs "/P" $0
  ${IfNot} ${Errors}
    StrCpy $VuPassive 1
  ${EndIf}
  ClearErrors
  ${GetOptions} $VuArgs "/UPDATE" $0
  ${IfNot} ${Errors}
    StrCpy $VuUpdate 1
  ${EndIf}
  ClearErrors
  ${GetOptions} $VuArgs "/R" $0
  ${IfNot} ${Errors}
    StrCpy $VuRelaunch 1
  ${EndIf}
  ClearErrors
  ${GetOptions} $VuArgs "/NS" $0
  ${IfNot} ${Errors}
    StrCpy $VuNoShortcuts 1
  ${EndIf}

  ; What is installed (read only).
  StrCpy $VuRegistered 0
  StrCpy $VuCompare ""
  ReadRegStr $0 HKCU "${UNINSTKEY}" "UninstallString"
  ReadRegStr $VuRegVersion HKCU "${UNINSTKEY}" "DisplayVersion"
  ${If} $0 != ""
    StrCpy $VuRegistered 1
    ${If} $VuRegVersion != ""
      ${VersionCompare} "${VERSION}" "$VuRegVersion" $VuCompare
    ${EndIf}
  ${EndIf}

  ; Can this computer run it? Checked before anything is changed.
  StrCpy $0 ""
  ${IfNot} ${RunningX64}
    StrCpy $0 "32-bit Windows"
  ${ElseIfNot} ${AtLeastBuild} ${MIN_BUILD}
    StrCpy $0 "Windows build below ${MIN_BUILD}"
  ${ElseIf} ${IsNativeARM64}
  ${AndIfNot} ${AtLeastBuild} 22000
    StrCpy $0 "Windows 10 on Arm (no x64 emulation)"
  ${EndIf}
  ${If} $0 != ""
    ${VU_LOG} "refused: $0"
    Call VU_Refuse
  ${EndIf}

  ; One setup at a time.
  System::Call 'kernel32::CreateMutexW(p 0, i 0, w "${SETUP_MUTEX}") p .r1 ?e'
  Pop $0
  ${If} $0 = 183
    ${VU_LOG} "another setup is running"
    ${IfNot} ${Silent}
      MessageBox MB_OK|MB_ICONEXCLAMATION "$(VU_ANOTHER)"
    ${EndIf}
    SetErrorLevel 14
    Quit
  ${EndIf}

  ; A run without arguments over an older registered copy: what app releases
  ; up to 0.7.5 do, and a double-click. Same rule as the Tauri hook
  ; (src-tauri/windows/installer-hooks.nsh), which relaunched itself with
  ; these switches; here they are simply set.
  ${If} $VuArgs == ""
  ${AndIf} $VuRegistered == 1
  ${AndIf} $VuCompare == 1
    StrCpy $VuPassive 1
    StrCpy $VuUpdate 1
    StrCpy $VuRelaunch 1
    StrCpy $VuTakeover 1
  ${EndIf}

  ${If} $VuRegistered != 1
    StrCpy $VuMode "first"
    StrCpy $VuWelcomeText "$(VU_WELCOME_FIRST)"
  ${ElseIf} $VuCompare == 0
    StrCpy $VuMode "repair"
    StrCpy $VuWelcomeText "$(VU_WELCOME_REPAIR)"
  ${ElseIf} $VuCompare == 2
    StrCpy $VuMode "downgrade"
    StrCpy $VuWelcomeText "$(VU_WELCOME_DOWNGRADE)"
  ${Else}
    StrCpy $VuMode "upgrade"
    StrCpy $VuWelcomeText "$(VU_WELCOME_UPGRADE)"
  ${EndIf}
  ${If} $VuPassive == 1
    SetAutoClose true
  ${EndIf}
  ${VU_LOG} "mode $VuMode, registered $VuRegistered [$VuRegVersion], passive $VuPassive, update $VuUpdate, relaunch $VuRelaunch, takeover $VuTakeover, folder $INSTDIR"
FunctionEnd

; Starts the installed app unless a copy is running. A running copy may be
; on its way out: the 0.7.x updaters start the installer and then quit,
; which can take about 5 s while they end their child processes. So wait up
; to $VuWait ticks of 250 ms for it to go; one still running after that is
; a copy the user keeps open and is left alone (no second copy).
; $VuBack: 1 once started.
Function VU_BringBack
  StrCpy $VuBack 0
  ${Do}
    StrCpy $VuKill 0
    StrCpy $VuTarget "$INSTDIR\${MAINEXE}"
    Call VU_FindProcesses
    ${If} $VuHits = 0
      ${VU_LOG} "start the installed app again"
      Exec '"$INSTDIR\${MAINEXE}"'
      StrCpy $VuBack 1
      Return
    ${EndIf}
    ${If} $VuWait <= 0
      ${VU_LOG} "the installed app is still running; left as it is"
      Return
    ${EndIf}
    IntOp $VuWait $VuWait - 1
    Sleep 250
  ${Loop}
FunctionEnd

; Unsupported Windows: change nothing, bring the installed app back, say why,
; exit. The app comes back at once if it is gone already; if it is still
; there, it is checked again after the message (it may have been quitting).
Function VU_Refuse
  StrCpy $1 0
  ${If} $VuRegistered == 1
  ${AndIf} ${FileExists} "$INSTDIR\${MAINEXE}"
    StrCpy $1 1
    ${If} $VuRelaunch == 1
    ${OrIf} $VuArgs == ""
      StrCpy $1 2
      StrCpy $VuWait 0
      Call VU_BringBack
    ${EndIf}
  ${EndIf}
  ${IfNot} ${Silent}
    ${If} $1 == 0
      MessageBox MB_OK|MB_ICONINFORMATION|MB_TOPMOST|MB_SETFOREGROUND "$(VU_TOO_OLD)"
    ${Else}
      MessageBox MB_OK|MB_ICONINFORMATION|MB_TOPMOST|MB_SETFOREGROUND "$(VU_TOO_OLD_KEPT)"
    ${EndIf}
  ${EndIf}
  ${If} $1 == 2
  ${AndIf} $VuBack == 0
    StrCpy $VuWait 40
    Call VU_BringBack
  ${EndIf}
  SetErrorLevel 10
  Quit
FunctionEnd

Function VU_PreWelcome
  ${If} $VuPassive == 1
    Abort
  ${EndIf}
FunctionEnd

; The folder is chosen on a first install only; later runs use the registered one.
Function VU_PreDirectory
  ${If} $VuPassive == 1
  ${OrIf} $VuRegistered == 1
    Abort
  ${EndIf}
FunctionEnd

Function VU_PreFinish
  ${If} $VuPassive == 1
    Abort
  ${EndIf}
FunctionEnd

Function VU_ShowFinish
  ${If} $VuRegistered == 1
    ${NSD_Uncheck} $mui.FinishPage.ShowReadme
  ${EndIf}
FunctionEnd

Function VU_RunApp
  ${VU_LOG} "start $INSTDIR\${MAINEXE}"
  Exec '"$INSTDIR\${MAINEXE}"'
FunctionEnd

Function VU_DesktopShortcut
  SetOutPath "$INSTDIR"
  CreateShortcut "$DESKTOP\${PRODUCT}.lnk" "$INSTDIR\${MAINEXE}"
FunctionEnd

; Nothing in the installation was changed: clear the staging folder, start
; the old app again if this setup ended it or the caller asked for a
; relaunch, show $VuFailText (unless silent or empty), exit with $VuFailCode.
Function VU_FailUnchanged
  ${VU_LOG} "failed with $VuFailCode; installation unchanged"
  ${If} $VuPhase == "unpack"
    ; SetOutPath made the last unpack folder the current directory. Step
    ; out before cleanup. A preflight refusal hasn't touched staging yet.
    SetOutPath "$TEMP"
    RMDir /r "$VuStage"
    RMDir "$INSTDIR"
  ${EndIf}
  ${If} $VuRegistered == 1
  ${AndIf} ${FileExists} "$INSTDIR\${MAINEXE}"
    ${If} $VuEnded > 0
    ${OrIf} $VuRelaunch == 1
      StrCpy $VuWait 40
      Call VU_BringBack
    ${EndIf}
  ${EndIf}
  ${IfNot} ${Silent}
  ${AndIf} $VuFailText != ""
    MessageBox MB_OK|MB_ICONSTOP "$VuFailText"
  ${EndIf}
  SetErrorLevel $VuFailCode
  Quit
FunctionEnd

; Resolve the mount point (also for a not-yet-created install folder), then
; its volume GUID so two mount points on the same volume count together.
!macro VU_VOLUME_SPACE _path _volume _free
  System::Call 'kernel32::GetVolumePathNameW(w "${_path}", w .r0, i ${NSIS_MAX_STRLEN}) i .r1'
  StrCmp $1 0 space_unknown
  System::Call 'kernel32::GetVolumeNameForVolumeMountPointW(w r0, w .${_volume}, i ${NSIS_MAX_STRLEN}) i .r1'
  StrCmp $1 0 space_unknown
  System::Call 'kernel32::GetDiskFreeSpaceExW(w r0, *l .${_free}, p 0, p 0) i .r1'
  StrCmp $1 0 space_unknown
!macroend

; $0 describes the allocation, $1 is available bytes, $2 is payload KB.
Function VU_RequireSpace
  System::Int64Op $1 / 1024
  Pop $1
  System::Int64Op $2 * 11
  Pop $2
  System::Int64Op $2 / 10
  Pop $2
  !ifdef TEST_NEED_EXTRA_KB
    System::Int64Op $2 + ${TEST_NEED_EXTRA_KB}
    Pop $2
  !endif
  System::Int64Op $1 < $2
  Pop $3
  ${If} $3 == 1
    ${VU_LOG} "not enough space for $0: $1 KB free, $2 KB needed"
    System::Int64Op $2 / 1024
    Pop $VuNeedMb
    StrCpy $VuFailText "$(VU_NO_SPACE)"
    StrCpy $VuFailCode 15
    Call VU_FailUnchanged
  ${EndIf}
FunctionEnd

Function VU_CheckSpace
  !insertmacro VU_VOLUME_SPACE "$INSTDIR" r4 r5
  !insertmacro VU_VOLUME_SPACE "$TEMP" r6 r7
  ; Solid decompression writes a copy to TEMP while File writes staging.
  ${If} $4 == $6
    StrCpy $0 "temp and staging"
    System::Int64Op ${ESTIMATED_KB} * 2
    Pop $2
  ${Else}
    StrCpy $0 "staging"
    StrCpy $1 $5
    StrCpy $2 ${ESTIMATED_KB}
    Call VU_RequireSpace
    StrCpy $0 "temp"
    StrCpy $2 ${ESTIMATED_KB}
  ${EndIf}
  StrCpy $1 $7
  Call VU_RequireSpace
  Return
space_unknown:
  ${VU_LOG} "free space unknown; not checked"
FunctionEnd

Function VU_VerifyOne
  ${IfNot} ${FileExists} "$VuStage\$VuEntry"
  ${OrIf} ${FileExists} "$VuStage\$VuEntry\*.*"
    StrCpy $VuMissing $VuEntry
    StrCpy $VuStop 1
  ${EndIf}
FunctionEnd

; An existing file that is about to be replaced must open exclusively for
; writing and deleting: nothing else (a running copy, a scanner) holds it.
Function VU_ProbeOne
  ${If} ${FileExists} "$INSTDIR\$VuEntry"
    SetFileAttributes "$INSTDIR\$VuEntry" NORMAL
    StrCpy $0 "$INSTDIR\$VuEntry"
    System::Call 'kernel32::CreateFileW(w r0, i 0x40010000, i 0, p 0, i 3, i 0x80, p 0) p .r1 ?e'
    Pop $2
    ${If} $1 = -1
      StrCpy $VuBusy $VuEntry
      StrCpy $VuBusyError $2
      StrCpy $VuStop 1
    ${Else}
      System::Call 'kernel32::CloseHandle(p r1)'
    ${EndIf}
  ${EndIf}
FunctionEnd

; Old entries that the new version no longer has (not in the staging folder).
Function VU_PlanOne
  ${IfNot} ${FileExists} "$VuStage\$VuEntry"
    FileWrite $VuPlanFh "$VuEntry$\r$\n"
  ${EndIf}
FunctionEnd

Function VU_MoveOne
  ${IfNot} ${FileExists} "$VuStage\$VuEntry"
  ${AndIf} ${FileExists} "$INSTDIR\$VuEntry"
    Return ; moved on an earlier try
  ${EndIf}
  StrCpy $VuDir $VuEntry
  Call VU_ParentDir
  ${If} $VuDir != ""
    CreateDirectory "$INSTDIR\$VuDir"
  ${EndIf}
  StrCpy $0 "$VuStage\$VuEntry"
  StrCpy $1 "$INSTDIR\$VuEntry"
  StrCpy $3 0
  ${Do}
    System::Call 'kernel32::MoveFileExW(w r0, w r1, i 1) i .r2 ?e' ; MOVEFILE_REPLACE_EXISTING
    Pop $4
    ${If} $2 <> 0
      ${Break}
    ${EndIf}
    IntOp $3 $3 + 1
    ${If} $3 >= 25
      StrCpy $VuFailed $VuEntry
      StrCpy $VuStop 1
      ${VU_LOG} "could not move in $VuEntry (error $4)"
      Return
    ${EndIf}
    Sleep 200
  ${Loop}
  IntOp $VuMoved $VuMoved + 1
!ifdef TEST_EXIT_AFTER_MOVES
  ${If} $VuMoved = ${TEST_EXIT_AFTER_MOVES}
    ${VU_LOG} "test build: exit after $VuMoved files"
    System::Call 'kernel32::ExitProcess(i 78)'
  ${EndIf}
!endif
FunctionEnd

; A file the new version dropped. If it can't go now it stays listed in the
; new manifest, so the next update or the uninstaller removes it.
Function VU_DeleteOne
  ${If} ${FileExists} "$INSTDIR\$VuEntry"
    SetFileAttributes "$INSTDIR\$VuEntry" NORMAL
    ClearErrors
    Delete "$INSTDIR\$VuEntry"
    ${If} ${Errors}
      ${VU_LOG} "could not delete $VuEntry; kept in the manifest"
      FileWrite $VuCarryFh "$VuEntry$\r$\n"
    ${Else}
      ${VU_LOG} "deleted $VuEntry"
    ${EndIf}
  ${EndIf}
  Call VU_RemoveEmptyParents
FunctionEnd

Function VU_Register
  WriteRegStr HKCU "${MANUPRODUCTKEY}" "" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayName" "${PRODUCT}"
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayIcon" '"$INSTDIR\${MAINEXE}"'
  WriteRegStr HKCU "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTKEY}" "Publisher" "${MANUFACTURER}"
  WriteRegStr HKCU "${UNINSTKEY}" "InstallLocation" '"$INSTDIR"'
  WriteRegStr HKCU "${UNINSTKEY}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegStr HKCU "${UNINSTKEY}" "MainBinaryName" "${MAINEXE}"
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTKEY}" "NoRepair" 1
  WriteRegDWORD HKCU "${UNINSTKEY}" "EstimatedSize" ${ESTIMATED_KB}
FunctionEnd

; Updates (and /UPDATE, /NS) leave shortcuts alone, so one the user deleted
; stays deleted. A first install gets the Start menu entry and, passive or
; silent, the desktop shortcut (the wizard asks on its last page). A repair or
; downgrade through the wizard restores the Start menu entry.
Function VU_Shortcuts
  ${If} $VuNoShortcuts == 1
  ${OrIf} $VuUpdate == 1
    Return
  ${EndIf}
  ${If} $VuPassive == 1
  ${OrIf} ${Silent}
    ${If} $VuRegistered == 1
      Return
    ${EndIf}
    Call VU_DesktopShortcut
  ${EndIf}
  SetOutPath "$INSTDIR"
  CreateShortcut "$SMPROGRAMS\${PRODUCT}.lnk" "$INSTDIR\${MAINEXE}"
FunctionEnd

Section "-Install"
  StrCpy $VuStage "$INSTDIR\${STAGING}"
  StrCpy $VuMoved 0

  ; The wizard asks before closing a running copy.
  ${If} $VuPassive != 1
  ${AndIfNot} ${Silent}
    StrCpy $VuKill 0
    StrCpy $VuTarget "$INSTDIR\${MAINEXE}"
    Call VU_FindProcesses
    ${If} $VuHits > 0
      ${IfNot} ${Cmd} `MessageBox MB_OKCANCEL|MB_ICONINFORMATION "$(VU_RUNNING)" IDOK`
        ${VU_LOG} "cancelled: the app is running"
        SetErrorLevel 1
        Quit
      ${EndIf}
    ${EndIf}
  ${EndIf}

  ; 1. Unpack next to the installed files; the running app is not touched yet.
  ;    A file that can't be written is skipped (SetOverwrite try: no NSIS
  ;    Abort/Retry/Ignore box, no abort) and the check below catches it.
  Call VU_CheckSpace
  StrCpy $VuPhase "unpack"
  RMDir /r "$VuStage"
  SetDetailsPrint none
  SetOverwrite try
  ClearErrors
  !include "${PAYLOAD}"
  StrCpy $VuUnpackError 0
  ${If} ${Errors}
    StrCpy $VuUnpackError 1 ; a skipped file may be a stale leftover that exists
  ${EndIf}
  SetOverwrite on
  SetDetailsPrint both
!ifdef TEST_ABORT_IN_UNPACK
  ${VU_LOG} "test build: abort while unpacking"
  Abort
!endif

  StrCpy $VuMissing ""
  StrCpy $VuList "$VuStage\${MANIFEST}"
  ${IfNot} ${FileExists} "$VuList"
    StrCpy $VuMissing "${MANIFEST}"
  ${Else}
    GetFunctionAddress $VuCb VU_VerifyOne
    Call VU_ForEach
  ${EndIf}
  ${If} $VuMissing == ""
  ${AndIf} $VuUnpackError == 1
    StrCpy $VuMissing "(a file could not be written)"
  ${EndIf}
  ${If} $VuMissing != ""
    ${VU_LOG} "unpacked files incomplete: $VuMissing"
    StrCpy $VuFailText "$(VU_UNPACK_FAILED)"
    StrCpy $VuFailCode 13
    Call VU_FailUnchanged
  ${EndIf}
  ${VU_LOG} "unpacked"
!ifdef TEST_EXIT_AFTER_UNPACK
  ${VU_LOG} "test build: exit after unpacking"
  System::Call 'kernel32::ExitProcess(i 77)'
!endif

  ; 2. End the app, then make sure nothing holds a file about to be replaced.
  ${Do}
    Call VU_StopApp
    StrCpy $VuTry 0
    ${Do}
      StrCpy $VuBusy ""
      StrCpy $VuList "$VuStage\${MANIFEST}"
      GetFunctionAddress $VuCb VU_ProbeOne
      Call VU_ForEach
      ${If} $VuBusy == ""
        ${Break}
      ${EndIf}
      IntOp $VuTry $VuTry + 1
      ${If} $VuTry >= 25
        ${Break}
      ${EndIf}
      Sleep 200
    ${Loop}
    ${If} $VuBusy == ""
      ${Break}
    ${EndIf}
    ${VU_LOG} "in use: $VuBusy (error $VuBusyError)"
    StrCpy $VuFailCode 11
    StrCpy $VuFailText ""
    ${If} ${Silent}
      Call VU_FailUnchanged
    ${EndIf}
    ${IfNot} ${Cmd} `MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "$(VU_IN_USE)" IDRETRY`
      Call VU_FailUnchanged
    ${EndIf}
  ${Loop}

  ; 3. Which installed files the new version drops: from the installed
  ;    manifest, or the Tauri 0.7.x layout when there is none.
  ${If} ${FileExists} "$INSTDIR\${MANIFEST}"
    StrCpy $VuList "$INSTDIR\${MANIFEST}"
  ${Else}
    Call VU_WriteTauriList
  ${EndIf}
  StrCpy $VuPlan "$PLUGINSDIR\drop.txt"
  FileOpen $VuPlanFh "$VuPlan" w
  GetFunctionAddress $VuCb VU_PlanOne
  Call VU_ForEach
  FileClose $VuPlanFh

  ; 4. Move the new files in (a rename on the same disk, file by file).
  StrCpy $VuPhase "replace"
  ${Do}
    StrCpy $VuFailed ""
    StrCpy $VuList "$VuStage\${MANIFEST}"
    GetFunctionAddress $VuCb VU_MoveOne
    Call VU_ForEach
    ${If} $VuFailed == ""
      ${Break}
    ${EndIf}
    ; Mixed old and new files now. The registration and the manifest still
    ; name the old version, so running this installer again completes it.
    ${If} ${Silent}
    ${OrIfNot} ${Cmd} `MessageBox MB_RETRYCANCEL|MB_ICONSTOP "$(VU_WRITE_FAILED)" IDRETRY`
      ${VU_LOG} "failed with 12 after $VuMoved files; run setup again to finish"
      SetErrorLevel 12
      Quit
    ${EndIf}
  ${Loop}
  ${VU_LOG} "moved in $VuMoved files"

  ; 5. Delete what the new version dropped; 0.7.2 and earlier also had a
  ;    vendored CLI in cli\ (removed only when both entry files show it is ours).
  StrCpy $VuCarry "$PLUGINSDIR\carry.txt"
  FileOpen $VuCarryFh "$VuCarry" w
  StrCpy $VuList $VuPlan
  GetFunctionAddress $VuCb VU_DeleteOne
  Call VU_ForEach
  FileClose $VuCarryFh
  ${If} ${FileExists} "$INSTDIR\cli\bin\vibe-usage.js"
  ${AndIf} ${FileExists} "$INSTDIR\cli\package.json"
    RMDir /r "$INSTDIR\cli"
    ${VU_LOG} "removed the 0.7.2 CLI folder"
  ${EndIf}

  ; 6. Uninstaller, then the manifest: from here it names what is installed.
  ClearErrors
  WriteUninstaller "$INSTDIR\uninstall.exe"
  ${If} ${Errors}
    StrCpy $VuFailed "uninstall.exe"
    ${VU_LOG} "could not write uninstall.exe"
    ${IfNot} ${Silent}
      MessageBox MB_OK|MB_ICONSTOP "$(VU_WRITE_FAILED)"
    ${EndIf}
    SetErrorLevel 12
    Quit
  ${EndIf}
  StrCpy $0 "$VuStage\${MANIFEST}"
  StrCpy $1 "$INSTDIR\${MANIFEST}"
  System::Call 'kernel32::MoveFileExW(w r0, w r1, i 1) i .r2 ?e'
  Pop $3
  ${If} $2 = 0
    StrCpy $VuFailed "${MANIFEST}"
    ${VU_LOG} "could not write the manifest (error $3)"
    ${IfNot} ${Silent}
      MessageBox MB_OK|MB_ICONSTOP "$(VU_WRITE_FAILED)"
    ${EndIf}
    SetErrorLevel 12
    Quit
  ${EndIf}
  FileOpen $VuCarryFh "$VuCarry" r
  FileOpen $0 "$INSTDIR\${MANIFEST}" a
  FileSeek $0 0 END
  ${Do}
    ClearErrors
    FileRead $VuCarryFh $1
    ${If} ${Errors}
      ${Break}
    ${EndIf}
    FileWrite $0 $1
  ${Loop}
  FileClose $0
  FileClose $VuCarryFh

  ; 7. Registration and shortcuts, as the Tauri installer wrote them.
  Call VU_Register
  Call VU_Shortcuts
  SetOutPath "$INSTDIR"
  RMDir /r "$VuStage"
  ${VU_LOG} "installed ${VERSION}"
SectionEnd

Function .onInstSuccess
  ${If} $VuRelaunch == 1
    ${If} $VuPassive == 1
    ${OrIf} ${Silent}
      Call VU_RunApp
    ${EndIf}
  ${EndIf}
FunctionEnd

; NSIS still aborts the section by itself when writing an unpacked file
; fails halfway (it shows its own message; silent runs get here at once,
; others when the window is closed). Before the first file is moved nothing
; was changed, so recover as for any other failure then.
Function .onInstFailed
  ${If} $VuPhase == "replace"
    ${VU_LOG} "setup aborted while replacing files; run setup again to finish"
    SetErrorLevel 12
  ${Else}
    ${VU_LOG} "unpacking failed"
    StrCpy $VuFailText ""
    StrCpy $VuFailCode 13
    Call VU_FailUnchanged
  ${EndIf}
FunctionEnd

Function VU_OnAbort
  ${VU_LOG} "cancelled in the wizard"
FunctionEnd

; ---------------------------------------------------------------------------
; Uninstaller
; ---------------------------------------------------------------------------
Function un.onInit
  SetShellVarContext current
  InitPluginsDir
  StrCpy $VuDeleteData 0
  StrCpy $VuEnded 0
  Call un.VU_OpenLog
  ${VU_LOG} "${PRODUCT} ${VERSION} uninstall from $INSTDIR"
FunctionEnd

; The checkbox goes under the folder field of the confirm page, placed in
; dialog units so it scales with the page.
Function un.VU_ConfirmShow
  FindWindow $1 "#32770" "" $HWNDPARENT
  System::Call '*(i 0, i 70, i 300, i 12) p .r2'
  System::Call 'user32::MapDialogRect(p r1, p r2)'
  System::Call '*$2(i .r3, i .r4, i .r5, i .r6)'
  System::Free $2
  System::Call 'user32::CreateWindowExW(i 0, w "BUTTON", w "$(VU_DELETE_DATA)", i 0x50010003, i r3, i r4, i r5, i r6, p r1, p 0, p 0, p 0) p .r0'
  StrCpy $VuDeleteDataBox $0
  SendMessage $HWNDPARENT ${WM_GETFONT} 0 0 $0
  SendMessage $VuDeleteDataBox ${WM_SETFONT} $0 1
FunctionEnd

Function un.VU_ConfirmLeave
  SendMessage $VuDeleteDataBox ${BM_GETCHECK} 0 0 $VuDeleteData
FunctionEnd

; A Run value named $5 is removed only when it starts this installation's
; program ($VuTarget, quoted or not). The release and the external-test build
; may share the value name, so the name alone proves nothing.
Function un.VU_RunValueIfOurs
  ReadRegStr $0 HKCU "${RUNKEY}" "$5"
  ${If} $0 == ""
    Return
  ${EndIf}
  StrCpy $1 $0 1
  ${If} $1 == '"'
    StrCpy $0 $0 "" 1
  ${EndIf}
  ${ForEach} $6 0 1 + 1
    ${If} $6 = 0
      StrCpy $2 $VuTarget
    ${Else}
      StrCpy $2 "$INSTDIR\${MAINEXE}"
    ${EndIf}
    StrLen $3 $2
    StrCpy $1 $0 $3
    StrCpy $4 $0 1 $3
    ${If} $1 == $2
      ${If} $4 == ""
      ${OrIf} $4 == '"'
      ${OrIf} $4 == " "
        DeleteRegValue HKCU "${RUNKEY}" "$5"
        ${VU_LOG} "removed the autostart entry $5"
        Return
      ${EndIf}
    ${EndIf}
  ${Next}
FunctionEnd

; Deletes one installed file; 3 s of retries (a scanner may hold it), then
; deletion at restart and exit code 3010, as the Tauri uninstall hook did for
; node.exe. After the first such file the rest get one try each.
Function un.VU_DeleteOne
  ${If} ${FileExists} "$INSTDIR\$VuEntry"
    SetFileAttributes "$INSTDIR\$VuEntry" NORMAL
    ${If} $VuReboot == 1
      StrCpy $1 1
    ${Else}
      StrCpy $1 30
    ${EndIf}
    ${Do}
      ClearErrors
      Delete "$INSTDIR\$VuEntry"
      ${IfNot} ${Errors}
        ${Break}
      ${EndIf}
      IntOp $1 $1 - 1
      ${If} $1 <= 0
        Delete /REBOOTOK "$INSTDIR\$VuEntry"
        StrCpy $VuReboot 1
        ${VU_LOG} "delete at restart: $VuEntry"
        ${Break}
      ${EndIf}
      Sleep 100
    ${Loop}
  ${EndIf}
  Call un.VU_RemoveEmptyParents
FunctionEnd

Section "Uninstall"
  StrCpy $VuReboot 0
  Call un.VU_StopApp

  ; Autostart entries that start this copy (checked while the program exists,
  ; so its long path can be resolved).
  StrCpy $VuTarget "$INSTDIR\${MAINEXE}"
  StrCpy $0 $VuTarget
  System::Call 'kernel32::GetLongPathNameW(w r0, w .r1, i ${NSIS_MAX_STRLEN}) i .r2'
  ${If} $2 <> 0
    StrCpy $VuTarget $1
  ${EndIf}
  StrCpy $5 "${PRODUCT}"
  Call un.VU_RunValueIfOurs
!if "${PRODUCT}" != "Vibe Usage"
  StrCpy $5 "Vibe Usage"
  Call un.VU_RunValueIfOurs
!endif

  ${If} ${FileExists} "$INSTDIR\${MANIFEST}"
    StrCpy $VuList "$INSTDIR\${MANIFEST}"
  ${Else}
    Call un.VU_WriteTauriList
  ${EndIf}
  GetFunctionAddress $VuCb un.VU_DeleteOne
  Call un.VU_ForEach
  Delete "$INSTDIR\${MANIFEST}"
  Delete "$INSTDIR\uninstall.exe"
  RMDir /r "$INSTDIR\${STAGING}"
  RMDir /REBOOTOK "$INSTDIR"

  Delete "$SMPROGRAMS\${PRODUCT}.lnk"
  Delete "$DESKTOP\${PRODUCT}.lnk"
  ${If} $VuDeleteData = 1
    RMDir /r "$APPDATA\${IDENTIFIER}"
    RMDir /r "$LOCALAPPDATA\${IDENTIFIER}"
    ${VU_LOG} "deleted the app's settings and local data"
  ${EndIf}
  DeleteRegKey HKCU "${UNINSTKEY}"
  DeleteRegKey HKCU "${MANUPRODUCTKEY}"
  DeleteRegKey /ifempty HKCU "Software\${MANUFACTURER}"

  ${If} $VuReboot == 1
    SetErrorLevel 3010
    ${VU_LOG} "uninstalled; some files go at restart"
  ${Else}
    ${VU_LOG} "uninstalled"
  ${EndIf}
SectionEnd
