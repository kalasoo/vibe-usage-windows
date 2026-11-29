; The native installer, uninstaller and Tauri fallback read the same file list.
!macro VU_MANIFEST_FUNCTIONS UN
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
  ClearErrors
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
!macroend
