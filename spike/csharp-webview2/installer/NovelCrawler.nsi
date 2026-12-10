; NovelCrawler 安装器（按用户安装，复刻 electron-builder 的升级/卸载路径）
; 编译：makensis /DVERSION=x.y.z /DVERSION4=x.y.z.0 [/DSMOKE] [/DOUTDIR=out] NovelCrawler.nsi
; 冒烟版使用独立 GUID / 产品名，绝不污染真实卸载记录与快捷方式。
;
; 自绘向导（installer/wizard）用它做静默安装后端，通过环境变量传参：
;   NOVELCRAWLER_INSTALL_DIR        目标目录（避免 /D= 带空格时被引号破坏）
;   NOVELCRAWLER_SKIP_DESKTOP=1     不创建桌面快捷方式
;   NOVELCRAWLER_SKIP_STARTMENU=1   不创建开始菜单快捷方式
;   NOVELCRAWLER_STAGE_FILE=<path>  写入安装阶段，供向导轮询显示进度
;   NOVELCRAWLER_LAUNCH_AFTER=1     安装结束后启动应用（旧 electron-updater 静默升级）
; 直接运行或 /S 直装时这些变量不存在，行为与旧版完全一致。

Unicode true
ManifestDPIAware true

!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!include "StrFunc.nsh"

${StrLoc}

!ifndef VERSION
  !define VERSION "0.0.0"
!endif
!ifndef VERSION4
  !define VERSION4 "0.0.0.0"
!endif

!ifdef SMOKE
  !define PRODUCT_NAME "NovelCrawler Smoke"
  !define PRODUCT_ID "NovelCrawlerSmoke"
  !define UNINST_GUID "51d5281e-8853-5f8a-b570-000000000001"
  !define SHORTCUT_NAME "NovelCrawler Smoke"
  !define OUT_BASE "NovelCrawlerSmoke-Setup"
!else
  !define PRODUCT_NAME "NovelCrawler"
  !define PRODUCT_ID "NovelCrawler"
  !define UNINST_GUID "51d5281e-8853-5f8a-b570-457f69f3bcdf"
  !define SHORTCUT_NAME "NovelCrawler"
  !define OUT_BASE "NovelCrawler-Setup"
!endif

; 新版宿主与旧 Electron 版的可执行文件名一致，升级时 taskkill 一个名字即可覆盖两者。
!define APP_EXE "NovelCrawler.exe"
!define UNINST_EXE "Uninstall NovelCrawler.exe"
!define UNINST_ROOT "Software\Microsoft\Windows\CurrentVersion\Uninstall"

!ifndef OUTDIR
  !define OUTDIR "out"
!endif

Name "${PRODUCT_NAME} ${VERSION}"
OutFile "${OUTDIR}\${OUT_BASE}-${VERSION}.exe"
InstallDir "$LOCALAPPDATA\Programs\${PRODUCT_ID}"
InstallDirRegKey HKCU "${UNINST_ROOT}\${UNINST_GUID}" "InstallLocation"
RequestExecutionLevel user
; 不要用 /SOLID：solid LZMA 下改一个字节，后面整个压缩流位移，
; 内容定义分块（blockmap）复用率实测只有 0.2%，增量更新等于失效；
; 非 solid 时每个文件独立压缩，未变化文件可被完整复用（实测 82.5%），体积仅 +0.6%。
SetCompressor lzma
SetCompressorDictSize 64
ShowInstDetails show
ShowUninstDetails show
BrandingText "${PRODUCT_NAME} ${VERSION}"
Icon "..\..\..\app.ico"
UninstallIcon "..\..\..\app.ico"

VIProductVersion "${VERSION4}"
VIAddVersionKey "ProductName" "${PRODUCT_NAME}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "FileDescription" "${PRODUCT_NAME} 安装程序"
VIAddVersionKey "CompanyName" "Origin-XiChen"
VIAddVersionKey "LegalCopyright" "MIT License"

!define MUI_ABORTWARNING
!define MUI_ICON "..\..\..\app.ico"
!define MUI_UNICON "..\..\..\app.ico"
!define MUI_WELCOMEPAGE_TITLE "安装 ${PRODUCT_NAME} ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "本向导将把 ${PRODUCT_NAME} 安装到此电脑。$\r$\n$\r$\n升级安装会自动关闭正在运行的旧版本并就地更新（更换安装目录时清理旧目录），保留书架与阅读记录（%APPDATA%\NovelCrawler）。"
!ifndef SMOKE
  !define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"
  !define MUI_FINISHPAGE_RUN_TEXT "立即启动 ${PRODUCT_NAME}"
!endif
!define MUI_FINISHPAGE_LINK "项目主页"
!define MUI_FINISHPAGE_LINK_LOCATION "https://github.com/Origin-XiChen/NovelCrawler"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "English"

; 本次安装是否真的执行过旧卸载程序：没执行过就绝不能进入等待循环（见 WaitLegacyUninstallFinished）。
Var LegacyUninstallerRan

; ---------------------------------------------------------------------------
; 旧安装目录探测：只认「卸载器确实存在」的记录，避免被指向已删除目录的过期条目带偏。
; ---------------------------------------------------------------------------
Function DetectLegacyInstallDir
  StrCpy $R0 ""
  ReadRegStr $1 HKCU "${UNINST_ROOT}\${UNINST_GUID}" "UninstallString"
  ${If} $1 == ""
    ReadRegStr $1 HKLM "${UNINST_ROOT}\${UNINST_GUID}" "UninstallString"
  ${EndIf}
  ${If} $1 != ""
    StrCpy $2 $1 1
    ${If} $2 == '"'
      StrCpy $1 $1 '' 1
      ${StrLoc} $2 "$1" ".exe" ">"
      ${If} $2 != ""
        IntOp $2 $2 + 4
        StrCpy $1 $1 $2
        ${GetParent} "$1" $R0
      ${EndIf}
    ${EndIf}
  ${EndIf}
  ${If} $R0 != ""
    ${IfNot} ${FileExists} "$R0\${UNINST_EXE}"
      StrCpy $R0 ""
    ${EndIf}
  ${EndIf}
FunctionEnd

; ---------------------------------------------------------------------------
; 环境变量传入的目录兜底校验：拒绝盘符/共享根、系统与个人目录的根部。
; 卸载器按 .novelcrawler 标记整目录删除，装到这些位置会造成灾难性后果。
; 输入 $R1，结果 $R0=1 合法。
; ---------------------------------------------------------------------------
Function ValidateInstallDir
  StrCpy $R0 "1"
  ${If} $R1 == ""
    StrCpy $R0 "0"
    Return
  ${EndIf}
  StrCpy $R2 $R1 1 -1
  ${If} $R2 == "\"
  ${OrIf} $R2 == "/"
    StrCpy $R0 "0"
    Return
  ${EndIf}
  StrCpy $R2 $R1 2
  StrCpy $R3 $R2 1 -1
  ${If} $R3 == ":"
    StrCpy $R3 $R1 1 2
    ${If} $R3 != "\"
    ${AndIf} $R3 != "/"
      StrCpy $R0 "0"
      Return
    ${EndIf}
  ${EndIf}
  StrCpy $R2 $R1 2
  ${If} $R2 == "\\"
    StrCpy $R4 0
    StrCpy $R5 0
    vd_unc_loop:
      StrCpy $R6 $R1 1 $R5
      ${If} $R6 == ""
        Goto vd_unc_done
      ${EndIf}
      ${If} $R6 == "\"
        IntOp $R4 $R4 + 1
      ${EndIf}
      IntOp $R5 $R5 + 1
      Goto vd_unc_loop
    vd_unc_done:
    ${If} $R4 < 4
      StrCpy $R0 "0"
      Return
    ${EndIf}
  ${EndIf}
  ${GetParent} "$PROFILE" $R2
  ${GetParent} "$LOCALAPPDATA" $R3
  ${GetParent} "$APPDATA" $R4
  ; NSIS 没有 $COMMONAPPDATA / $COMMONPROGRAMS，ProgramData 走环境变量，公共程序目录用 $COMMONSTARTMENU。
  ReadEnvStr $R5 "PROGRAMDATA"
  ${If} $R1 == "$WINDIR"
  ${OrIf} $R1 == "$PROGRAMFILES"
  ${OrIf} $R1 == "$PROGRAMFILES32"
  ${OrIf} $R1 == "$PROGRAMFILES64"
  ${OrIf} $R1 == "$COMMONFILES"
  ${OrIf} $R1 == $R5
  ${OrIf} $R1 == "$COMMONSTARTMENU"
  ${OrIf} $R1 == "$COMMONDESKTOP"
  ${OrIf} $R1 == "$PROFILE"
  ${OrIf} $R1 == "$LOCALAPPDATA"
  ${OrIf} $R1 == "$LOCALAPPDATA\Programs"
  ${OrIf} $R1 == "$APPDATA"
  ${OrIf} $R1 == "$DESKTOP"
  ${OrIf} $R1 == "$DOCUMENTS"
  ${OrIf} $R1 == "$TEMP"
  ${OrIf} $R1 == $R2
  ${OrIf} $R1 == $R3
  ${OrIf} $R1 == $R4
    StrCpy $R0 "0"
  ${EndIf}
FunctionEnd

; ---------------------------------------------------------------------------
; 执行旧卸载器（QuietUninstallString 优先），文件缺失时静默跳过。
; ---------------------------------------------------------------------------
Function RunLegacyUninstaller
  ReadRegStr $1 HKCU "${UNINST_ROOT}\${UNINST_GUID}" "QuietUninstallString"
  ${If} $1 == ""
    ReadRegStr $1 HKCU "${UNINST_ROOT}\${UNINST_GUID}" "UninstallString"
  ${EndIf}
  ${If} $1 == ""
    ReadRegStr $1 HKLM "${UNINST_ROOT}\${UNINST_GUID}" "QuietUninstallString"
  ${EndIf}
  ${If} $1 == ""
    ReadRegStr $1 HKLM "${UNINST_ROOT}\${UNINST_GUID}" "UninstallString"
  ${EndIf}
  ${If} $1 == ""
    Return
  ${EndIf}
  StrCpy $2 $1 1
  ${If} $2 != '"'
    Return
  ${EndIf}
  StrCpy $2 $1 '' 1
  ${StrLoc} $3 "$2" ".exe" ">"
  ${If} $3 == ""
    Return
  ${EndIf}
  IntOp $3 $3 + 4
  StrCpy $2 $2 $3
  ${IfNot} ${FileExists} "$2"
    DetailPrint "旧卸载程序不存在，跳过：$2"
    Return
  ${EndIf}
  Call CleanTempUninstallerDirs
  DetailPrint "正在执行旧版本卸载程序…"
  StrCpy $LegacyUninstallerRan "1"
  ExecWait '$1' $4
  DetailPrint "旧卸载程序退出码：$4"
FunctionEnd

; ---------------------------------------------------------------------------
; 清理历史卸载器遗留的 %TEMP%\~nsu*.tmp 工作目录。
; NSIS 卸载器会在这些目录里放 Un*.exe 并可能因杀软占用删不干净，
; 等待逻辑以"目录出现/消失"为准，遗留会误判为仍在运行，必须先清掉。
; ---------------------------------------------------------------------------
Function CleanTempUninstallerDirs
  FindFirst $R4 $R5 "$TEMP\~nsu*"
  ctu_loop:
    StrCmp $R5 "" ctu_done
    RMDir /r "$TEMP\$R5"
    FindNext $R4 $R5
    Goto ctu_loop
  ctu_done:
  FindClose $R4
FunctionEnd

; ---------------------------------------------------------------------------
; NSIS 卸载器会把自身复制到 %TEMP% 后由原进程立即退出，ExecWait 等不到真正的删除动作；
; 不等它结束就复制新文件时，旧卸载器的 RMDir /r 会把刚写入的文件删掉一部分
; （曾致升级后缺 DLL 启动崩溃、首次安装报"未找到 exe"）。
; 实测（2026-12-01）：复制目标是 $TEMP\~nsu*.tmp\Un*.exe（子目录），不是 $TEMP\Un_*.exe；
; Defender 实时扫描下单文件删除可能拖到数十秒，等待上限放宽到 180 秒。
; 注意：只有本次真的执行过旧卸载器才等待。全新安装时 %TEMP% 里若有陈旧的 ~nsu* 目录，
; 宽泛匹配会让安装白白空转（曾整体拖长到 3 分钟），这是"安装很久"的主要来源。
; ---------------------------------------------------------------------------
Function WaitLegacyUninstallFinished
  StrCmp $LegacyUninstallerRan "1" 0 wl_done
  StrCpy $R7 0
  wl_loop:
    IntOp $R7 $R7 + 1
    StrCpy $R6 ""
    FindFirst $R4 $R5 "$TEMP\~nsu*"
    wl_scan:
      StrCmp $R5 "" wl_scan_done
      StrCpy $R6 "1"
      FindNext $R4 $R5
      Goto wl_scan
    wl_scan_done:
    FindClose $R4
    StrCmp $R6 "" wl_done
    Sleep 300
    IntCmp $R7 600 wl_timeout wl_loop wl_timeout
  wl_timeout:
    DetailPrint "旧卸载器未在等待时间内结束，继续安装。"
  wl_done:
FunctionEnd

; ---------------------------------------------------------------------------
; 旧卸载器缺失时清理 Electron 残留（仅在识别到 Electron 特征时动手）。
; ---------------------------------------------------------------------------
Function CleanLegacyFiles
  ${If} ${FileExists} "$INSTDIR\icudtl.dat"
    ${If} ${FileExists} "$INSTDIR\resources\app.asar"
      DetailPrint "清理旧版 Electron 残留文件…"
      RMDir /r "$INSTDIR\resources"
      RMDir /r "$INSTDIR\locales"
      Delete "$INSTDIR\chrome_100_percent.pak"
      Delete "$INSTDIR\chrome_200_percent.pak"
      Delete "$INSTDIR\icudtl.dat"
      Delete "$INSTDIR\ffmpeg.dll"
      Delete "$INSTDIR\libEGL.dll"
      Delete "$INSTDIR\libGLESv2.dll"
      Delete "$INSTDIR\vk_swiftshader.dll"
      Delete "$INSTDIR\vulkan-1.dll"
      Delete "$INSTDIR\d3dcompiler_47.dll"
      Delete "$INSTDIR\LICENSE.electron.txt"
      Delete "$INSTDIR\LICENSES.chromium.html"
      Delete "$INSTDIR\version"
      Delete "$INSTDIR\snapshot_blob.bin"
      Delete "$INSTDIR\v8_context_snapshot.bin"
    ${EndIf}
  ${EndIf}
FunctionEnd

; ---------------------------------------------------------------------------
; WebView2 Runtime 检测：缺了就提示（应用本身首次启动也会引导），静默安装不拦截。
; 64 位系统上机器级安装登记在 32 位注册表视图；用户级安装登记在 HKCU。
; ---------------------------------------------------------------------------
Function CheckWebView2Runtime
  IfSilent done
  SetRegView 32
  ReadRegStr $0 HKLM "SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}" "pv"
  ReadRegStr $1 HKCU "SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}" "pv"
  SetRegView 64
  ${If} $0 == ""
  ${AndIf} $1 == ""
    MessageBox MB_ICONINFORMATION|MB_OK "未检测到 Microsoft Edge WebView2 Runtime。$\r$\n$\r$\n应用首次启动时会引导下载安装，也可以先装好再使用。"
  ${EndIf}
  done:
FunctionEnd

; ---------------------------------------------------------------------------
; 向导进度：把当前阶段写进 NOVELCRAWLER_STAGE_FILE，没有该变量时什么都不做。
; ---------------------------------------------------------------------------
Function WriteStage
  ReadEnvStr $R8 "NOVELCRAWLER_STAGE_FILE"
  ${If} $R8 == ""
    Return
  ${EndIf}
  ClearErrors
  FileOpen $R7 "$R8" w
  IfErrors ws_done
  FileWrite $R7 "$R9"
  FileClose $R7
  ws_done:
FunctionEnd

Function .onInit
  SetRegView 64
  ; /D= 优先级最高，出现时不改写目标目录（NSIS 在 .onInit 之后应用）。
  ${StrLoc} $0 "$CMDLINE" "/D=" ">"
  ${If} $0 == ""
    ReadEnvStr $R1 "NOVELCRAWLER_INSTALL_DIR"
    ${If} $R1 != ""
      ; 只接受盘符路径或 UNC；其余忽略，继续走旧目录探测。
      StrCpy $R2 $R1 2
      StrCpy $R3 $R2 1 -1
      ${If} $R3 == ":"
      ${OrIf} $R2 == "\\"
        Call ValidateInstallDir
        ${If} $R0 == "1"
          StrCpy $INSTDIR "$R1"
        ${Else}
          DetailPrint "拒绝不安全的安装目录：$R1"
          SetErrorLevel 2
          Abort
        ${EndIf}
      ${Else}
        DetailPrint "忽略无效的安装目录：$R1"
      ${EndIf}
    ${ElseIf} $INSTDIR == "$LOCALAPPDATA\Programs\${PRODUCT_ID}"
      Call DetectLegacyInstallDir
      ${If} $R0 != ""
        StrCpy $INSTDIR "$R0"
      ${EndIf}
    ${EndIf}
  ${EndIf}
FunctionEnd

Section "Install"
  SetShellVarContext current
  SetRegView 64

  StrCpy $R9 "stopping"
  Call WriteStage

  DetailPrint "正在关闭正在运行的 ${PRODUCT_NAME}…"
  nsExec::ExecToLog 'taskkill /IM ${APP_EXE} /F /T'
  Pop $0

  ; 旧版本可能注册过开机自启（Electron 资源管理器写法一并清掉）。
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "NovelCrawler"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "electron.app.NovelCrawler"

  StrCpy $R9 "uninstalling"
  Call WriteStage
  StrCpy $LegacyUninstallerRan "0"
  ; 同目录升级（目录里有本程序的接管标记）不跑旧卸载器：旧卸载器会整目录删除，
  ; 升级耗时的最大头就是"先删掉 591 个文件、Defender 扫一遍，再原样写一遍"。
  ; 改为就地覆盖（配合下方 SetOverwrite ifnewer 跳过未变化的文件）；卸载记录、
  ; 快捷方式在安装末尾都会重写，行为等价。换目录升级、旧版是 Electron 时代目录
  ; （无接管标记）时仍执行旧卸载程序。
  ${IfNot} ${FileExists} "$INSTDIR\.novelcrawler"
    Call RunLegacyUninstaller
    Call WaitLegacyUninstallFinished
  ${EndIf}
  Call CleanLegacyFiles

  ; 分块解压并写进度："installing:N" 由自绘向导映射到进度条。
  StrCpy $R9 "installing:10"
  Call WriteStage
  ; ifnewer：时间戳与包内一致的视为同一文件直接跳过（.NET 运行时 / NuGet 依赖
  ; 跨版本不变，通常是全部文件的三分之二）；新构建的产物时间戳必比旧版新，照常覆盖。
  SetOverwrite ifnewer
  SetOutPath "$INSTDIR"
  File /r /x web /x icon "_stage\payload\*"
  StrCpy $R9 "installing:55"
  Call WriteStage
  ; web 与 icon 必须回到各自的子目录：宿主只认 <安装目录>\web\app\index.html。
  ; 拆分分块时曾漏掉下面两处 SetOutPath，1.7.14 把 web 内容平铺到安装根目录，装完启动即退出。
  SetOutPath "$INSTDIR\web"
  File /r "_stage\payload\web\*"
  StrCpy $R9 "installing:82"
  Call WriteStage
  SetOutPath "$INSTDIR\icon"
  File /r "_stage\payload\icon\*"
  ${IfNot} ${FileExists} "$INSTDIR\${APP_EXE}"
    DetailPrint "主程序缺失，重新写入安装文件…"
    SetOutPath "$INSTDIR"
    File /r "_stage\payload\*"
  ${EndIf}
  WriteUninstaller "$INSTDIR\${UNINST_EXE}"
  StrCpy $R9 "installing:92"
  Call WriteStage

  ; 目录若像代码仓库（含 .git），不写接管标记：卸载时退化为只删本程序文件，
  ; 避免用户把应用装进工作区后被卸载器整体删除。
  ${IfNot} ${FileExists} "$INSTDIR\.git\HEAD"
    FileOpen $0 "$INSTDIR\.novelcrawler" w
    FileWrite $0 "${PRODUCT_ID} ${VERSION}$\r$\n"
    FileClose $0
    SetFileAttributes "$INSTDIR\.novelcrawler" HIDDEN
  ${EndIf}

  StrCpy $R9 "configuring"
  Call WriteStage

  ReadEnvStr $R6 "NOVELCRAWLER_SKIP_STARTMENU"
  ${If} $R6 != "1"
    CreateDirectory "$SMPROGRAMS\${PRODUCT_NAME}"
    CreateShortCut "$SMPROGRAMS\${PRODUCT_NAME}\${SHORTCUT_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
  ${EndIf}
  ReadEnvStr $R6 "NOVELCRAWLER_SKIP_DESKTOP"
  ${If} $R6 != "1"
    CreateShortCut "$DESKTOP\${SHORTCUT_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
  ${EndIf}

  WriteRegStr HKCU "${UNINST_ROOT}\${UNINST_GUID}" "DisplayName" "${PRODUCT_NAME}"
  WriteRegStr HKCU "${UNINST_ROOT}\${UNINST_GUID}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINST_ROOT}\${UNINST_GUID}" "Publisher" "Origin-XiChen"
  WriteRegStr HKCU "${UNINST_ROOT}\${UNINST_GUID}" "DisplayIcon" "$INSTDIR\${APP_EXE},0"
  WriteRegStr HKCU "${UNINST_ROOT}\${UNINST_GUID}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_ROOT}\${UNINST_GUID}" "UninstallString" '"$INSTDIR\${UNINST_EXE}" /currentuser'
  WriteRegStr HKCU "${UNINST_ROOT}\${UNINST_GUID}" "QuietUninstallString" '"$INSTDIR\${UNINST_EXE}" /currentuser /S'
  WriteRegDWORD HKCU "${UNINST_ROOT}\${UNINST_GUID}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST_ROOT}\${UNINST_GUID}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  WriteRegDWORD HKCU "${UNINST_ROOT}\${UNINST_GUID}" "EstimatedSize" $0

  Call CheckWebView2Runtime

  StrCpy $R9 "done"
  Call WriteStage

  ReadEnvStr $R6 "NOVELCRAWLER_LAUNCH_AFTER"
  ${If} $R6 == "1"
    Exec '"$INSTDIR\${APP_EXE}"'
  ${EndIf}
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  SetRegView 64

  nsExec::ExecToLog 'taskkill /IM ${APP_EXE} /F /T'
  Pop $0

  Delete "$DESKTOP\${SHORTCUT_NAME}.lnk"
  RMDir /r "$SMPROGRAMS\${PRODUCT_NAME}"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "NovelCrawler"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "electron.app.NovelCrawler"
  DeleteRegKey HKCU "${UNINST_ROOT}\${UNINST_GUID}"

  ; 用户数据在 %APPDATA%\NovelCrawler，本卸载器从不触碰。
  ${If} ${FileExists} "$INSTDIR\.novelcrawler"
    Delete "$INSTDIR\.novelcrawler"
    RMDir /r "$INSTDIR"
  ${Else}
    ; 无标记（例如装进代码仓库）时只删程序文件：web/ 可能是用户源码，绝不能递归删除。
    DetailPrint "未找到安装标记，仅删除本程序文件。"
    Delete "$INSTDIR\${APP_EXE}"
    Delete "$INSTDIR\${UNINST_EXE}"
  ${EndIf}
SectionEnd
