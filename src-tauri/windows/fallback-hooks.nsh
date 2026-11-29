; Selected only by the fallback build's Tauri config overlay.
!define VU_NATIVE_FALLBACK
!include "${__FILEDIR__}\installer-hooks.nsh"
!include "${__FILEDIR__}\..\..\native\installer\manifest.nsh"

Var VuList
Var VuFh
Var VuLine
Var VuEntry
Var VuCb
Var VuStop
Var VuChar
Var VuIdx
Var VuDir
!insertmacro VU_MANIFEST_FUNCTIONS ""

Function VuDeleteNativeFile
  ; These have already been overwritten by the frozen bundle. Its uninstaller
  ; and the manifest itself are not payload entries either.
  ${If} $VuEntry == "vibe-usage-app.exe"
  ${OrIf} $VuEntry == "cli-bootstrap.mjs"
  ${OrIf} $VuEntry == "node\node.exe"
  ${OrIf} $VuEntry == "THIRD_PARTY_NOTICES.md"
  ${OrIf} $VuEntry == "uninstall.exe"
  ${OrIf} $VuEntry == "install-manifest.txt"
    Return
  ${EndIf}
  ; DeleteFileW takes a literal file name. Missing entries are OK on retry.
  Push $0
  Push $1
  System::Call 'kernel32::DeleteFileW(w "$INSTDIR\$VuEntry") i .r0 ?e'
  Pop $1
  ${If} $0 == 0
  ${AndIf} $1 != 2
  ${AndIf} $1 != 3
    DetailPrint "Cannot remove $VuEntry (Windows error $1)"
    StrCpy $VuStop 1
  ${Else}
    Call VU_RemoveEmptyParents
  ${EndIf}
  Pop $1
  Pop $0
FunctionEnd

Function VuCleanNativeInstall
  StrCpy $VuList "$INSTDIR\install-manifest.txt"
  IfFileExists "$VuList" 0 done
  ; VU_ForEach also serves native upgrades from installs with no manifest.
  ; Here a present but unreadable manifest must be retained for retry.
  GetFunctionAddress $VuCb VuDeleteNativeFile
  Call VU_ForEach
  IfErrors failed
  StrCmp $VuStop 1 failed
  ClearErrors
  Delete "$VuList"
  IfErrors failed done
  failed:
    SetErrorLevel 12
    Abort "未能清理旧版安装文件，请关闭 Vibe Usage 后带参数 /P /UPDATE /R 重新运行此安装包。"
  done:
FunctionEnd
