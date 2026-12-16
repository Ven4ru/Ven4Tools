; ============================================================================
; Ven4Tools.Setup.nsi — установщик Ven4Tools Launcher
; ============================================================================
; Компиляция (из корня репозитория):
;   makensis /INPUTCHARSET UTF8 /DVERSION=2.1.0 installer\Ven4Tools.Setup.nsi
; Обычно вызывается через build_installer.ps1 — он передаёт VERSION,
; PUBLISH_DIR и OUTFILE автоматически.
;
; Ключевые решения:
;   - Установка в %LOCALAPPDATA%\Ven4Tools\Launcher — не требует прав
;     администратора (RequestExecutionLevel user, без UAC).
;   - Страницы выбора папки НЕТ намеренно: лаунчер проверяет, что он
;     запущен именно из этой папки (LauncherUpdateService), путь фиксирован.
;   - Повторный запуск установщика поверх старой версии = тихое обновление:
;     процесс лаунчера закрывается, файлы перезаписываются (SetOverwrite on).
;
; Режим тихого самообновления (запускается самим лаунчером):
;   Ven4Tools.Setup-X.Y.Z.exe /S /UPDATE /WAITPID=<pid> /RELAUNCH
;     /UPDATE   — обновить уже установленную копию: дождаться завершения
;                 лаунчера, сделать бэкап exe, поставить новую версию,
;                 проверить её и при неудаче откатить бэкап;
;     /WAITPID= — PID процесса лаунчера, завершения которого нужно дождаться;
;     /RELAUNCH — запустить лаунчер после установки (или после отката).
;   В этом режиме НЕ создаются ярлыки и НЕ трогаются автозапуск,
;   настройки и каталог клиента — обновляется только exe лаунчера,
;   деинсталлятор и версия в «Программы и компоненты».
;   Коды возврата: 0 — успех; 3 — установка не удалась, выполнен откат;
;   4 — версия нового exe не совпала с ожидаемой; 5 — файл лаунчера занят.
;   Тот же код с версией пишется в HKCU\Software\Ven4Tools, LauncherUpdateResult:
;   лаунчер сообщает итог при следующем запуске.
;   Тихая установка (/S без /UPDATE — winget, install.ps1) на Windows 10 19041–19045
;   без обновлений (UBR < 6456) завершается кодом 6: обычная версия там не запустится.
; ============================================================================

Unicode true

; --- Параметры сборки (переопределяются через /D из build_installer.ps1) ---
!ifndef VERSION
  !define VERSION "2.1.0"
!endif
!ifndef PUBLISH_DIR
  !define PUBLISH_DIR "..\Ven4Tools.Launcher\bin\Release\net10.0-windows\win-x64\publish"
!endif
!ifndef OUTFILE
  !define OUTFILE "..\_release\Ven4Tools.Setup-${VERSION}.exe"
!endif

; --- Константы приложения ---
!define APP_NAME    "Ven4Tools Launcher"
!define EXE_NAME    "Ven4Tools.Launcher.exe"
!define CLIENT_EXE  "Ven4Tools.exe"
!define PUBLISHER   "Ven4ru"
!define SITE_URL    "https://ven4tools.ru"
; Версия для Windows 10 без обновлений на странице загрузки (окно CheckOldWindows10).
!define LEGACY_DOWNLOAD_URL "https://ven4tools.ru/?scene=download#legacy-win10"
!define REPO_URL    "https://github.com/Ven4ru/Ven4Tools"
!define UNINST_KEY  "Software\Microsoft\Windows\CurrentVersion\Uninstall\Ven4Tools"
!define RUN_KEY     "Software\Microsoft\Windows\CurrentVersion\Run"
!define RUN_APPROVED_KEY "Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"
; Имя значения автозапуска совпадает с тем, что пишет сам лаунчер
; (MainWindow.Settings.cs → SetAutostart), чтобы галка в трее и установщик
; управляли одной и той же записью реестра.
!define RUN_VALUE   "Ven4Tools.Launcher"
; Выбор языка — общий для установщика, лаунчера и клиента ("ru" или "en").
!define LANG_KEY    "Software\Ven4Tools"
!define LANG_VALUE  "Language"
; Итог тихого самообновления «код;версия» — его читает и стирает лаунчер при
; следующем запуске (LauncherUpdateResult.cs): иначе неудача проходила молча.
!define UPDATE_RESULT_VALUE "LauncherUpdateResult"
!ifndef LANG_PACK_EN
  !define LANG_PACK_EN "..\Localization\packs\launcher-en.json"
!endif
!define DATA_DIR    "$LOCALAPPDATA\Ven4Tools"
!define SM_DIR      "$SMPROGRAMS\Ven4Tools"

Name "${APP_NAME} ${VERSION}"
OutFile "${OUTFILE}"
InstallDir "$LOCALAPPDATA\Ven4Tools\Launcher"
RequestExecutionLevel user
SetCompressor /SOLID lzma
ShowInstDetails show
ShowUninstDetails show
BrandingText "Ven4Tools — ven4tools.ru"

; --- Метаданные exe-файла установщика ---
; ProductName — «Ven4Tools», как у клиента и лаунчера (условие подписи кода). APP_NAME
; не трогаем: от него зависят папка установки, ярлыки и запись в «Программах и компонентах».
VIProductVersion "${VERSION}.0"
VIAddVersionKey /LANG=1049 "ProductName"     "Ven4Tools"
VIAddVersionKey /LANG=1049 "ProductVersion"  "${VERSION}"
VIAddVersionKey /LANG=1049 "FileVersion"     "${VERSION}.0"
VIAddVersionKey /LANG=1049 "FileDescription" "Установщик ${APP_NAME}"
VIAddVersionKey /LANG=1049 "CompanyName"     "${PUBLISHER}"
VIAddVersionKey /LANG=1049 "LegalCopyright"  "© ${PUBLISHER}"
VIAddVersionKey /LANG=1033 "ProductName"     "Ven4Tools"
VIAddVersionKey /LANG=1033 "ProductVersion"  "${VERSION}"
VIAddVersionKey /LANG=1033 "FileVersion"     "${VERSION}.0"
VIAddVersionKey /LANG=1033 "FileDescription" "${APP_NAME} Setup"
VIAddVersionKey /LANG=1033 "CompanyName"     "${PUBLISHER}"
VIAddVersionKey /LANG=1033 "LegalCopyright"  "© ${PUBLISHER}"

; ============================================================================
; Интерфейс (Modern UI 2)
; ============================================================================
!include "MUI2.nsh"
!include "FileFunc.nsh"

!define MUI_ICON   "..\Ven4Tools.Launcher\icon.ico"
!define MUI_UNICON "..\Ven4Tools.Launcher\icon.ico"
!define MUI_ABORTWARNING

; Тексты страниц — языковыми строками (см. «Тексты на двух языках» ниже):
; установщик говорит на языке, выбранном в первом окне.
!define MUI_WELCOMEPAGE_TITLE "$(TEXT_WelcomeTitle)"
!define MUI_WELCOMEPAGE_TEXT "$(TEXT_WelcomeText)"

; Окно выбора языка. Подписи сразу на двух языках: до выбора язык ещё неизвестен.
!define MUI_LANGDLL_WINDOWTITLE "Язык / Language"
; Текст короткий: в окне помещаются две неширокие строки, длинная обрезается.
!define MUI_LANGDLL_INFO "Выберите язык программы.$\r$\nChoose the app language."

; Страницы установщика
!insertmacro MUI_PAGE_WELCOME
; Описание компонента — под списком, а не справа: в узком списке названия
; компонентов обрезались на обоих языках.
!define MUI_COMPONENTSPAGE_SMALLDESC
!insertmacro MUI_PAGE_COMPONENTS
!include nsDialogs.nsh
Var ConsentBox
Var ConsentChoice
Page custom ShowAnalytics LeaveAnalytics
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXE_NAME}"
!define MUI_FINISHPAGE_RUN_TEXT "$(TEXT_FinishRun)"
!insertmacro MUI_PAGE_FINISH

; Страницы деинсталлятора
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

; Свою .onGUIInit объявить нельзя — её определяет сам MUI2. Штатная точка
; расширения: MUI_CUSTOMFUNCTION_GUIINIT, MUI вызовет её из своей .onGUIInit.
; Определение обязано идти ДО MUI_LANGUAGE, сама функция описана ниже, после секций.
!define MUI_CUSTOMFUNCTION_GUIINIT Ven4GuiInit

; Русский идёт первым: он язык исходных текстов. Какой язык показать, решает .onInit.
!insertmacro MUI_LANGUAGE "Russian"
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_RESERVEFILE_LANGDLL

; ============================================================================
; Тексты на двух языках
; ============================================================================
LangString TEXT_WelcomeTitle ${LANG_RUSSIAN} "Установка ${APP_NAME} ${VERSION}"
LangString TEXT_WelcomeTitle ${LANG_ENGLISH} "${APP_NAME} ${VERSION} Setup"
!ifdef WIN10_LEGACY
LangString TEXT_WelcomeText  ${LANG_RUSSIAN} "Мастер установит ${APP_NAME} — бесплатный установщик программ для Windows.$\r$\n$\r$\nЭто версия для Windows 10 без обновлений: она запускается и на старых сборках Windows 10, где обычная версия падает. На такой Windows лаунчер предложит её обновить, а если не обновлять — поставит Ven4Tools, который работает и так.$\r$\n$\r$\nЛаунчер будет установлен в профиль пользователя и не требует прав администратора.$\r$\n$\r$\nНажмите «Далее» для продолжения."
LangString TEXT_WelcomeText  ${LANG_ENGLISH} "This wizard will install ${APP_NAME}, a free app installer for Windows.$\r$\n$\r$\nThis is the edition for Windows 10 without updates: it also runs on old Windows 10 builds where the regular edition crashes. On such Windows the launcher offers to update it, and if you skip the update, it installs a Ven4Tools that works anyway.$\r$\n$\r$\nThe launcher is installed into your user profile and does not need administrator rights.$\r$\n$\r$\nClick Next to continue."
!else
LangString TEXT_WelcomeText  ${LANG_RUSSIAN} "Мастер установит ${APP_NAME} — бесплатный установщик программ для Windows.$\r$\n$\r$\nЛаунчер будет установлен в профиль пользователя и не требует прав администратора.$\r$\n$\r$\nНажмите «Далее» для продолжения."
LangString TEXT_WelcomeText  ${LANG_ENGLISH} "This wizard will install ${APP_NAME}, a free app installer for Windows.$\r$\n$\r$\nThe launcher is installed into your user profile and does not need administrator rights.$\r$\n$\r$\nClick Next to continue."
!endif
LangString TEXT_FinishRun    ${LANG_RUSSIAN} "Запустить ${APP_NAME}"
LangString TEXT_FinishRun    ${LANG_ENGLISH} "Launch ${APP_NAME}"

LangString NAME_SecMain      ${LANG_RUSSIAN} "Лаунчер Ven4Tools (обязательно)"
LangString NAME_SecMain      ${LANG_ENGLISH} "Ven4Tools Launcher (required)"
LangString NAME_SecAutorun   ${LANG_RUSSIAN} "Автозапуск при входе в Windows"
LangString NAME_SecAutorun   ${LANG_ENGLISH} "Start when you sign in to Windows"
LangString NAME_SecWinget    ${LANG_RUSSIAN} "Установить Winget (рекомендуется)"
LangString NAME_SecWinget    ${LANG_ENGLISH} "Install Winget (recommended)"
LangString NAME_SecWingetHas ${LANG_RUSSIAN} "Установить Winget (уже установлен — будет пропущено)"
LangString NAME_SecWingetHas ${LANG_ENGLISH} "Install Winget (already installed — will be skipped)"
LangString NAME_SecChoco     ${LANG_RUSSIAN} "Установить Chocolatey (опционально)"
LangString NAME_SecChoco     ${LANG_ENGLISH} "Install Chocolatey (optional)"

; Имя ярлыка удаления в меню «Пуск». Деинсталлятор убирает оба варианта.
LangString NAME_UninstallLink ${LANG_RUSSIAN} "Удалить ${APP_NAME}"
LangString NAME_UninstallLink ${LANG_ENGLISH} "Uninstall ${APP_NAME}"

LangString TEXT_RemoveData ${LANG_RUSSIAN} "Удалить пользовательские данные?$\r$\n$\r$\nБудут удалены: логи, настройки, сохранённая сессия, записи для возврата «Очистки» и кэш установщиков.$\r$\nПапка: ${DATA_DIR}$\r$\n$\r$\nПеред этим оформление Windows из «Персонализации» (тема панели задач, ушки, «Свой Пуск», курсоры, обои, звуки) вернётся, каким было до Ven4Tools — Windows может спросить разрешение.$\r$\n$\r$\nПапка клиента Ven4Tools, если она находится вне этой папки (по умолчанию — в %LOCALAPPDATA%\Programs\Ven4Tools, у установок до версии 3.12 — в «Документах»), не удаляется — её можно удалить кнопкой «Удалить клиент» в лаунчере до деинсталляции."
LangString TEXT_RemoveData ${LANG_ENGLISH} "Delete user data?$\r$\n$\r$\nThis removes logs, settings, the saved session, Cleanup restore records and the installer cache.$\r$\nFolder: ${DATA_DIR}$\r$\n$\r$\nBefore that, the Windows look changed in Personalization (taskbar theme, ears, Venchik's Start, cursors, wallpaper, sounds) is restored to how it was before Ven4Tools — Windows may ask for permission.$\r$\n$\r$\nThe Ven4Tools client folder, if it is outside this folder (by default it is in %LOCALAPPDATA%\Programs\Ven4Tools, or in Documents for installs made before version 3.12), is not removed — you can remove it with the “Uninstall client” button in the launcher before uninstalling."

LangString TEXT_RevertFailed ${LANG_RUSSIAN} "Оформление Windows из «Персонализации» вернуть не удалось или удалось не полностью: клиент не найден, запрос прав отклонён или произошла ошибка (код $0).$\r$\n$\r$\nПосле удаления данных вернуть его будет не по чему.$\r$\n$\r$\nУдалить данные всё равно?"
LangString TEXT_RevertFailed ${LANG_ENGLISH} "The Windows look changed in Personalization was not restored, or not completely: the client was not found, the permission request was declined, or an error occurred (code $0).$\r$\n$\r$\nOnce the data is deleted, it can no longer be restored.$\r$\n$\r$\nDelete the data anyway?"

LangString TEXT_ClientRunning ${LANG_RUSSIAN} "Клиент Ven4Tools ещё работает, закрыть его отсюда нельзя: он запущен от имени администратора.$\r$\n$\r$\nЗакройте клиент (в том числе значок в трее) и нажмите «Повторить».$\r$\n«Прервать» отменит удаление, «Пропустить» продолжит его с работающим клиентом."
LangString TEXT_ClientRunning ${LANG_ENGLISH} "The Ven4Tools client is still running and cannot be closed from here: it runs as administrator.$\r$\n$\r$\nClose the client (including its tray icon) and choose Retry.$\r$\nAbort cancels the removal, Ignore continues with the client running."

LangString TEXT_ExeBusy ${LANG_RUSSIAN} "Не удалось заменить файл лаунчера:$\r$\n$INSTDIR\${EXE_NAME}$\r$\n$\r$\nВозможно, лаунчер ещё работает (в том числе от имени администратора) или файл проверяет антивирус. Закройте Ven4Tools Launcher и запустите установку ещё раз."
LangString TEXT_ExeBusy ${LANG_ENGLISH} "Could not replace the launcher file:$\r$\n$INSTDIR\${EXE_NAME}$\r$\n$\r$\nThe launcher may still be running (possibly as administrator), or an antivirus is scanning the file. Close Ven4Tools Launcher and run the setup again."

LangString TEXT_OldWin10 ${LANG_RUSSIAN} "Эта Windows 10 давно не обновлялась (сборка $R3.$R4).$\r$\n$\r$\nОбычная версия Ven4Tools на ней не запустится: в старых сборках Windows есть ошибка, из-за которой падают современные программы на .NET. Её исправляют обновления Windows.$\r$\n$\r$\n«Да» — открыть Центр обновления Windows.$\r$\n«Нет» — скачать версию Ven4Tools для Windows 10 без обновлений (откроется сайт).$\r$\n«Отмена» — всё равно установить эту версию."
LangString TEXT_OldWin10 ${LANG_ENGLISH} "This Windows 10 has not been updated for a long time (build $R3.$R4).$\r$\n$\r$\nThe regular edition of Ven4Tools will not start on it: old Windows builds have a bug that crashes modern .NET apps. Windows updates fix it.$\r$\n$\r$\n“Yes” opens Windows Update.$\r$\n“No” downloads the Ven4Tools edition for Windows 10 without updates (the website opens).$\r$\n“Cancel” installs this edition anyway."

; ============================================================================
; Параметры командной строки (режим самообновления)
; ============================================================================

Var UpdateMode   ; "1" — тихое самообновление (/UPDATE)
Var WaitPid      ; PID процесса лаунчера, завершения которого ждём (/WAITPID=)
Var Relaunch     ; "1" — перезапустить лаунчер после установки (/RELAUNCH)
Var RemoveData   ; "1" — при удалении стереть пользовательские данные (перед этим — откат «Персонализации»)

Function OpenInstallConsent
  Pop $0
  ExecShell "open" "https://ven4tools.ru/install-consent.html"
FunctionEnd
Function ShowAnalytics
  IfSilent skipAnalytics
  StrCmp $UpdateMode "1" skipAnalytics
  nsDialogs::Create 1018
  Pop $0
  StrCmp $0 error skipAnalytics
  ${If} $LANGUAGE == ${LANG_ENGLISH}
    !insertmacro MUI_HEADER_TEXT "Installation statistics" "Optional. All features are available without sharing."
    ${NSD_CreateLabel} 0 0 100% 78u "To improve the catalog and Popular rankings, ven4tools.ru receives the catalog code after a successful installation and the consent version. No account or device ID. Your IP is visible during delivery. Leave unchecked to decline. Uncheck anytime in Settings > Offline and privacy to stop sharing."
    Pop $0
    ${NSD_CreateLink} 0 79u 100% 15u "Read the separate consent"
    Pop $0
    ${NSD_OnClick} $0 OpenInstallConsent
    ${NSD_CreateCheckbox} 0 96u 100% 25u "I consent to sharing installation statistics with ven4tools.ru"
  ${Else}
    !insertmacro MUI_HEADER_TEXT "Статистика установок" "Участие добровольное. Отказ не ограничивает возможности."
    ${NSD_CreateLabel} 0 0 100% 78u "Для улучшения каталога и раздела «Популярные» ven4tools.ru получит код программы после успешной установки и версию согласия. Без аккаунта и ID устройства. При соединении виден IP. Для отказа оставьте поле пустым. Для отзыва снимите флажок в настройках «Офлайн и приватность». Отправка прекратится."
    Pop $0
    ${NSD_CreateLink} 0 79u 100% 15u "Прочитать отдельное согласие"
    Pop $0
    ${NSD_OnClick} $0 OpenInstallConsent
    ${NSD_CreateCheckbox} 0 96u 100% 25u "Согласен передавать статистику установок на ven4tools.ru"
  ${EndIf}
  Pop $ConsentBox
  StrCmp $ConsentChoice "1" 0 +2
    SendMessage $ConsentBox ${BM_SETCHECK} 1 0
  nsDialogs::Show
  Return
  skipAnalytics:
    Abort
FunctionEnd
Function LeaveAnalytics
  ${NSD_GetState} $ConsentBox $ConsentChoice
FunctionEnd

Function .onInit
  StrCpy $UpdateMode "0"
  StrCpy $WaitPid ""
  StrCpy $Relaunch "0"

  ${GetParameters} $R0

  ClearErrors
  ${GetOptions} $R0 "/UPDATE" $R1
  IfErrors no_update_flag
  StrCpy $UpdateMode "1"
  SetSilent silent
  no_update_flag:

  ClearErrors
  ${GetOptions} $R0 "/WAITPID=" $R1
  IfErrors no_waitpid_flag
  StrCpy $WaitPid $R1
  no_waitpid_flag:

  ClearErrors
  ${GetOptions} $R0 "/RELAUNCH" $R1
  IfErrors no_relaunch_flag
  StrCpy $Relaunch "1"
  no_relaunch_flag:

  ; PID принимается только целым числом — мусор в аргументах игнорируется
  ; (значение подставляется в командную строку tasklist).
  StrCmp $WaitPid "" pid_checked
  IntOp $R2 $WaitPid + 0
  StrCmp $R2 $WaitPid pid_checked
  StrCpy $WaitPid ""
  pid_checked:

  ; Язык. Сохранённый выбор (прошлая установка или настройки программ) важнее
  ; языка системы. Без выбора: русская Windows — русский, любая другая —
  ; английский (сам NSIS для незнакомого языка взял бы первый из списка, русский).
  ; Затем — окно выбора языка; в тихом режиме (/S, самообновление) его нет.
  Call ResolveLanguage
  ; Предупреждение о старой Windows 10 — до окна выбора языка: человек сразу видит главное,
  ; язык текста уже известен (сохранённый выбор или язык системы).
  Call CheckOldWindows10
  !insertmacro MUI_LANGDLL_DISPLAY
FunctionEnd

; Windows 10 20H1–22H2 (сборки 19041–19045) без обновлений: программы на .NET 10 там падают
; при запуске из-за ошибки теневого стека (CET), её исправляют обновления Windows. Проверено:
; 19045.2965 — падает, 19045.6456 — работает. Обычный установщик (не .NET) предупреждает
; заранее и предлагает открыть Центр обновления или скачать версию для Windows 10 без
; обновлений (лаунчер собран без CET_COMPAT, /DWIN10_LEGACY). Самообновление (/UPDATE)
; не проверяется: лаунчер обновляется установщиком своей же редакции. Тихая установка
; (/S — winget, install.ps1) завершается кодом 6 — спросить некого, а «успех» был бы ложным.
!define CET_OK_UBR 6456
!ifndef WIN10_LEGACY
Function CheckOldWindows10
  ; Самообновление (/UPDATE) не проверяем: лаунчер обновляется установщиком своей же редакции.
  StrCmp $UpdateMode "1" cet_done
  ReadRegStr $R3 HKLM "SOFTWARE\Microsoft\Windows NT\CurrentVersion" "CurrentBuildNumber"
  IntCmp $R3 19041 0 cet_done 0
  IntCmp $R3 19045 0 0 cet_done
  ReadRegDWORD $R4 HKLM "SOFTWARE\Microsoft\Windows NT\CurrentVersion" "UBR"
  IntCmp $R4 ${CET_OK_UBR} cet_done 0 cet_done
  ; Тихая установка (winget, install.ps1, /S): спросить некого, а «успех» дал бы программу, которая
  ; не запускается. Завершаемся кодом 6 — winget и скрипты покажут ошибку установки.
  IfSilent 0 cet_ask
    SetErrorLevel 6
    Abort
  cet_ask:
  MessageBox MB_YESNOCANCEL|MB_ICONEXCLAMATION "$(TEXT_OldWin10)" /SD IDCANCEL IDYES cet_open_update IDNO cet_open_legacy
  Goto cet_done
  cet_open_update:
    ExecShell "open" "ms-settings:windowsupdate"
    Quit
  cet_open_legacy:
    ExecShell "open" "${LEGACY_DOWNLOAD_URL}"
    Quit
  cet_done:
FunctionEnd
!else
; Лаунчер этой версии сам проверяет сборку Windows и первым экраном предлагает обновить
; её (Services/WindowsCetUpdate.cs) — установщику предупреждать не о чем.
Function CheckOldWindows10
FunctionEnd
!endif

Function ResolveLanguage
  ReadRegStr $R1 HKCU "${LANG_KEY}" "${LANG_VALUE}"
  StrCmp $R1 "en" language_english
  StrCmp $R1 "ru" language_russian
  StrCmp $LANGUAGE ${LANG_RUSSIAN} language_done language_english
  language_russian:
    StrCpy $LANGUAGE ${LANG_RUSSIAN}
    Goto language_done
  language_english:
    StrCpy $LANGUAGE ${LANG_ENGLISH}
  language_done:
FunctionEnd

; Английский языковой пакет лаунчера: ставится, только если выбран английский.
; Русский встроен в саму программу. Пакет лежит рядом с exe (lang\en.json), и
; лаунчер принимает его, только если пакет собран вместе с этим самым exe.
Function InstallLanguagePack
  StrCmp $LANGUAGE ${LANG_ENGLISH} 0 language_pack_remove
    SetOutPath "$INSTDIR\lang"
    SetOverwrite on
    File "/oname=en.json" "${LANG_PACK_EN}"
    SetOutPath "$INSTDIR"
    Goto language_pack_done
  language_pack_remove:
    Delete "$INSTDIR\lang\en.json"
    RMDir "$INSTDIR\lang"
  language_pack_done:
FunctionEnd

; ----------------------------------------------------------------------------
; Обнаружение установленного winget. Результат — "1"/"0" в $R3.
;
; Два независимых признака, как и в самом лаунчере:
;   1. псевдоним %LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe — есть на
;      обычной машине, но его может не быть сразу после установки winget (до
;      перезахода в систему) или когда псевдонимы отключены в параметрах Windows;
;   2. пакет Microsoft.DesktopAppInstaller_* в реестре развёртывания AppX —
;      читается обычным пользователем и не зависит от псевдонима.
; Каталог Program Files\WindowsApps не трогаем: перечислять его установщику,
; работающему без прав администратора, Windows не даёт.
; ----------------------------------------------------------------------------
Function IsWingetInstalled
  Push $0
  Push $1
  Push $2
  StrCpy $R3 "0"

  IfFileExists "$LOCALAPPDATA\Microsoft\WindowsApps\winget.exe" 0 check_registry
    StrCpy $R3 "1"
    Goto winget_detect_done

  check_registry:
  StrCpy $0 0
  registry_loop:
    EnumRegKey $1 HKCU       "Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages" $0
    StrCmp $1 "" winget_detect_done
    ; 30 символов — длина префикса "Microsoft.DesktopAppInstaller_"
    StrCpy $2 $1 30
    StrCmp $2 "Microsoft.DesktopAppInstaller_" 0 registry_next
      StrCpy $R3 "1"
      Goto winget_detect_done
    registry_next:
    IntOp $0 $0 + 1
    Goto registry_loop

  winget_detect_done:
  Pop $2
  Pop $1
  Pop $0
FunctionEnd

; ============================================================================
; Общие функции
; ============================================================================

; Деинсталлятор + регистрация в «Программы и компоненты» (HKCU).
; Вызывается и при обычной установке, и при тихом самообновлении —
; версия в реестре всегда соответствует установленному exe.
Function WriteUninstallRegistry
  WriteUninstaller "$INSTDIR\uninstall.exe"

  WriteRegStr   HKCU "${UNINST_KEY}" "DisplayName"          "${APP_NAME}"
  WriteRegStr   HKCU "${UNINST_KEY}" "DisplayVersion"       "${VERSION}"
  WriteRegStr   HKCU "${UNINST_KEY}" "Publisher"            "${PUBLISHER}"
  WriteRegStr   HKCU "${UNINST_KEY}" "InstallLocation"      "$INSTDIR"
  WriteRegStr   HKCU "${UNINST_KEY}" "DisplayIcon"          "$INSTDIR\${EXE_NAME}"
  WriteRegStr   HKCU "${UNINST_KEY}" "UninstallString"      '"$INSTDIR\uninstall.exe"'
  WriteRegStr   HKCU "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\uninstall.exe" /S'
  WriteRegStr   HKCU "${UNINST_KEY}" "URLInfoAbout"         "${SITE_URL}"
  WriteRegStr   HKCU "${UNINST_KEY}" "HelpLink"             "${REPO_URL}"
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoModify"             1
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoRepair"             1

  ; Реальный размер установки в КБ → EstimatedSize
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKCU "${UNINST_KEY}" "EstimatedSize" "$0"
FunctionEnd

; Ожидание завершения процесса лаунчера с PID из /WAITPID= (до 60 секунд).
; По таймауту процесс закрывается принудительно — как при обычной установке.
Function WaitForLauncherExit
  StrCmp $WaitPid "" wait_done
  StrCpy $R2 0
  wait_loop:
    ; find возвращает 0, пока процесс с этим PID и именем лаунчера жив
    nsExec::ExecToStack 'cmd /c tasklist /FI "PID eq $WaitPid" /FI "IMAGENAME eq ${EXE_NAME}" /NH /FO CSV | find "$WaitPid"'
    Pop $R3
    Pop $R4
    StrCmp $R3 "0" 0 wait_done
    IntOp $R2 $R2 + 1
    IntCmp $R2 60 wait_timeout 0 wait_timeout
    Sleep 1000
    Goto wait_loop
  wait_timeout:
    DetailPrint "Лаунчер не завершился за 60 секунд — закрываем принудительно"
    ; Именно процесс с этим PID, а не все по имени образа: иначе заодно убивался
    ; бы и экземпляр, запущенный пользователем уже после старта обновления, —
    ; возможно, посреди установки клиента. Такой экземпляр держит exe, и шаг
    ; бэкапа ниже штатно завершится кодом 5 без потери старой версии.
    nsExec::Exec 'taskkill /f /pid $WaitPid'
    Pop $R3
    Sleep 500
  wait_done:
FunctionEnd

; Запуск установленного лаунчера, если передан /RELAUNCH.
; Вызывается и при успехе, и после отката — пользователь не остаётся без лаунчера.
Function RelaunchInstalled
  StrCmp $Relaunch "1" 0 relaunch_skip
  IfFileExists "$INSTDIR\${EXE_NAME}" 0 relaunch_skip
  ; Лаунчер, запущенный «от имени администратора», запускал обновление с теми же
  ; правами, и после обновления оставался повышенным навсегда. Повышенный установщик
  ; запускает его через Проводник — с обычными правами пользователя.
  UserInfo::GetAccountType
  Pop $R8
  StrCmp $R8 "Admin" 0 relaunch_plain
    Exec '"$WINDIR\explorer.exe" "$INSTDIR\${EXE_NAME}"'
    Goto relaunch_skip
  relaunch_plain:
  Exec '"$INSTDIR\${EXE_NAME}"'
  relaunch_skip:
FunctionEnd

; Итог самообновления для лаунчера: $R9 — код возврата (0, 3, 4, 5).
Function WriteUpdateResult
  WriteRegStr HKCU "${LANG_KEY}" "${UPDATE_RESULT_VALUE}" "$R9;${VERSION}"
FunctionEnd

; Ожидание, пока закроются все процессы лаунчера (до 10 секунд) — после taskkill
; при обычной установке. Раньше вместо этого была пауза 0,5 с, и exe мог оказаться
; ещё занят. Процесс, который не закрылся, не мешает: exe заменяется переименованием.
Function WaitForLauncherProcessesGone
  StrCpy $R2 0
  gone_loop:
    nsExec::ExecToStack 'cmd /c tasklist /FI "IMAGENAME eq ${EXE_NAME}" /NH /FO CSV | find /I "${EXE_NAME}"'
    Pop $R3
    Pop $R4
    StrCmp $R3 "0" 0 gone_done
    IntOp $R2 $R2 + 1
    IntCmp $R2 20 gone_done 0 gone_done
    Sleep 500
    Goto gone_loop
  gone_done:
FunctionEnd

; Замена exe при обычной установке поверх. Писать поверх старого файла нельзя: его
; права могли оказаться «только для администраторов» (так их оставляло самообновление
; до 3.12.1 из повышенного лаунчера), или файл ещё держит процесс. Переименование
; разрешают права на саму папку, поэтому старый exe уходит в .old (с повторами),
; на его место ложится новый, и только потом .old удаляется.
Function ReplaceLauncherExe
  CreateDirectory "$INSTDIR"
  Delete "$INSTDIR\${EXE_NAME}.old"
  IfFileExists "$INSTDIR\${EXE_NAME}" 0 replace_write
  StrCpy $R2 0
  replace_rename:
    ClearErrors
    Rename "$INSTDIR\${EXE_NAME}" "$INSTDIR\${EXE_NAME}.old"
    IfErrors 0 replace_write
    IntOp $R2 $R2 + 1
    IntCmp $R2 10 replace_busy 0 replace_busy
    Sleep 1000
    Goto replace_rename
  replace_busy:
    DetailPrint "Файл лаунчера занят — установка прервана"
    MessageBox MB_OK|MB_ICONSTOP "$(TEXT_ExeBusy)" /SD IDOK
    SetErrorLevel 5
    Abort
  replace_write:
  SetOutPath "$INSTDIR"
  SetOverwrite on
  ClearErrors
  File "${PUBLISH_DIR}\${EXE_NAME}"
  IfErrors replace_failed
  ; Старый exe может ещё держать процесс, который не закрылся, — тогда .old
  ; останется и уберётся следующей установкой или удалением.
  Delete "$INSTDIR\${EXE_NAME}.old"
  Return
  replace_failed:
    Delete "$INSTDIR\${EXE_NAME}"
    IfFileExists "$INSTDIR\${EXE_NAME}.old" 0 +2
      Rename "$INSTDIR\${EXE_NAME}.old" "$INSTDIR\${EXE_NAME}"
    DetailPrint "Не удалось записать новый exe — возвращена прежняя версия"
    MessageBox MB_OK|MB_ICONSTOP "$(TEXT_ExeBusy)" /SD IDOK
    SetErrorLevel 3
    Abort
FunctionEnd

; Тихое самообновление установленной копии: бэкап → установка → проверка →
; при неудаче откат. Ярлыки, автозапуск, настройки и каталог клиента не трогаются.
Function UpdateInstall
  DetailPrint "Тихое самообновление ${APP_NAME} до версии ${VERSION}"

  ; 1. Новый exe — сразу в папку установки под временным именем, ДО того, как
  ;    трогать рабочий: долгая запись идёт, пока старый exe ещё на месте, а сама
  ;    замена ниже — два переименования на одном томе.
  ;    Не через $PLUGINSDIR, как было до 3.12.1: повышенный NSIS создаёт её с
  ;    правами «запись — только администраторам», переименование эти права
  ;    сохраняет, и exe после обновления из лаунчера «от имени администратора»
  ;    больше не перезаписывался без повышения. File создаёт файл прямо в папке
  ;    установки, и права он наследует от неё.
  CreateDirectory "$INSTDIR"
  Delete "$INSTDIR\${EXE_NAME}.new"
  SetOverwrite on
  ClearErrors
  File "/oname=$INSTDIR\${EXE_NAME}.new" "${PUBLISH_DIR}\${EXE_NAME}"
  IfErrors 0 stage_ok
    DetailPrint "Не удалось подготовить новый exe в папке установки — обновление отменено"
    Delete "$INSTDIR\${EXE_NAME}.new"
    StrCpy $R9 3
    Call WriteUpdateResult
    SetErrorLevel 3
    Call RelaunchInstalled
    Quit
  stage_ok:

  ; Контроль версии подготовленного exe.
  ${GetFileVersion} "$INSTDIR\${EXE_NAME}.new" $R5
  StrCmp $R5 "${VERSION}.0" version_ok
    DetailPrint "Версия нового exe ($R5) не совпадает с ожидаемой (${VERSION}.0) — отмена"
    Delete "$INSTDIR\${EXE_NAME}.new"
    StrCpy $R9 4
    Call WriteUpdateResult
    SetErrorLevel 4
    Call RelaunchInstalled
    Quit
  version_ok:

  ; 2. Ждём завершения процесса лаунчера, запустившего обновление
  Call WaitForLauncherExit

  ; 2а. Прошлое обновление оборвалось между переименованиями (отключение питания):
  ;     exe нет, а его копия лежит в .bak — возвращаем её, иначе шаг бэкапа ниже
  ;     сочтёт, что бэкапить нечего, и удалит единственную рабочую версию.
  IfFileExists "$INSTDIR\${EXE_NAME}" restore_done
  IfFileExists "$INSTDIR\${EXE_NAME}.bak" 0 restore_done
  Rename "$INSTDIR\${EXE_NAME}.bak" "$INSTDIR\${EXE_NAME}"
  restore_done:

  ; 3. Бэкап текущего exe. Rename не проходит, пока файл занят другим
  ;    процессом — это одновременно и проверка разблокировки (до 15 попыток).
  IfFileExists "$INSTDIR\${EXE_NAME}" 0 backup_done
  Delete "$INSTDIR\${EXE_NAME}.bak"
  StrCpy $R2 0
  backup_retry:
    ClearErrors
    Rename "$INSTDIR\${EXE_NAME}" "$INSTDIR\${EXE_NAME}.bak"
    IfErrors 0 backup_done
    IntOp $R2 $R2 + 1
    IntCmp $R2 15 backup_failed 0 backup_failed
    Sleep 1000
    Goto backup_retry
  backup_failed:
    DetailPrint "Файл лаунчера занят — обновление отменено, старая версия сохранена"
    Delete "$INSTDIR\${EXE_NAME}.new"
    StrCpy $R9 5
    Call WriteUpdateResult
    SetErrorLevel 5
    Call RelaunchInstalled
    Quit
  backup_done:

  ; 4. Подготовленный exe — на рабочее имя (переименование на том же томе)
  ClearErrors
  Rename "$INSTDIR\${EXE_NAME}.new" "$INSTDIR\${EXE_NAME}"
  IfErrors update_rollback

  ; 5. Проверка результата: файл на месте и его версия совпадает с ожидаемой
  IfFileExists "$INSTDIR\${EXE_NAME}" 0 update_rollback
  ${GetFileVersion} "$INSTDIR\${EXE_NAME}" $R5
  StrCmp $R5 "${VERSION}.0" update_ok update_rollback

  update_ok:
  ; 6. Успех: удаляем бэкап, обновляем деинсталлятор и версию в реестре
  Delete "$INSTDIR\${EXE_NAME}.bak"
  ; Языковой пакет меняется вместе с exe: прежний пакет новой сборке не подходит.
  Call InstallLanguagePack
  Call WriteUninstallRegistry
  StrCpy $R9 0
  Call WriteUpdateResult
  DetailPrint "Обновление до ${VERSION} завершено"
  Call RelaunchInstalled
  Return

  update_rollback:
  ; 7. Неудача: возвращаем бэкап на место и запускаем старую версию
  DetailPrint "Установка новой версии не удалась — откат на предыдущую"
  Delete "$INSTDIR\${EXE_NAME}.new"
  Delete "$INSTDIR\${EXE_NAME}"
  IfFileExists "$INSTDIR\${EXE_NAME}.bak" 0 rollback_done
  Rename "$INSTDIR\${EXE_NAME}.bak" "$INSTDIR\${EXE_NAME}"
  rollback_done:
  StrCpy $R9 3
  Call WriteUpdateResult
  SetErrorLevel 3
  Call RelaunchInstalled
  Quit
FunctionEnd

; ============================================================================
; Секции установки
; ============================================================================

Section "$(NAME_SecMain)" SEC_MAIN
  SectionIn RO

  ; Режим самообновления: только замена exe с бэкапом и откатом.
  StrCmp $UpdateMode "1" 0 normal_install
  Call UpdateInstall
  Goto section_done

  normal_install:
  ; Закрываем работающий лаунчер (переустановка поверх) и ждём, пока процесс
  ; действительно завершится. nsExec прячет окно консоли taskkill.
  nsExec::Exec 'taskkill /f /im "${EXE_NAME}"'
  Pop $0
  Call WaitForLauncherProcessesGone

  Call ReplaceLauncherExe

  ; Язык: пакет перевода — по выбранному языку. Сам выбор запоминается, только если
  ; его сделал человек: тихая установка (/S) оставляет «как в системе».
  Call InstallLanguagePack
  IfSilent language_choice_done
  StrCmp $LANGUAGE ${LANG_ENGLISH} 0 +3
    WriteRegStr HKCU "${LANG_KEY}" "${LANG_VALUE}" "en"
    Goto language_choice_done
  WriteRegStr HKCU "${LANG_KEY}" "${LANG_VALUE}" "ru"
  language_choice_done:
  IfSilent analytics_done
  StrCmp $UpdateMode "1" analytics_done
  StrCmp $ConsentChoice "" analytics_done
  StrCmp $ConsentChoice "1" 0 analytics_declined
  WriteRegDWORD HKCU "${LANG_KEY}" "InstallStatsConsent_20261216_1" 1
  Goto analytics_done
  analytics_declined:
  DeleteRegValue HKCU "${LANG_KEY}" "InstallStatsConsent_20261216_1"
  analytics_done:

  ; Удаляем задания от предыдущей незавершённой установки. Выбранные ниже
  ; опциональные секции создадут актуальные одноразовые маркеры заново.
  Delete "$INSTDIR\install-winget.pending"
  Delete "$INSTDIR\install-chocolatey.pending"

!ifndef WIN10_LEGACY
  ; Обычная сборка поверх версии для Windows 10 без обновлений: продолжение после обновления
  ; Windows обычный лаунчер не выполняет — запись автозапуска (запускала бы лаунчер при каждом
  ; входе), отметки и скачанный пакет обновления (~730 МБ) больше не нужны.
  DeleteRegValue HKCU "${RUN_KEY}" "Ven4ToolsAfterWindowsUpdate"
  RMDir /r "${DATA_DIR}\Launcher\windows-update"
  Delete "${DATA_DIR}\Launcher\windows-update-pending.txt"
  Delete "${DATA_DIR}\Launcher\windows-update-offer.txt"
!endif

  ; Ярлыки: рабочий стол + меню «Пуск» (только при обычной установке —
  ; тихое самообновление не воссоздаёт удалённые пользователем ярлыки)
  CreateShortCut "$DESKTOP\${APP_NAME}.lnk" "$INSTDIR\${EXE_NAME}" "" "$INSTDIR\${EXE_NAME}" 0
  CreateDirectory "${SM_DIR}"
  CreateShortCut "${SM_DIR}\${APP_NAME}.lnk" "$INSTDIR\${EXE_NAME}" "" "$INSTDIR\${EXE_NAME}" 0
  ; Ярлык удаления — на выбранном языке; вариант на другом языке мог остаться от прошлой установки.
  Delete "${SM_DIR}\Удалить ${APP_NAME}.lnk"
  Delete "${SM_DIR}\Uninstall ${APP_NAME}.lnk"
  CreateShortCut "${SM_DIR}\$(NAME_UninstallLink).lnk" "$INSTDIR\uninstall.exe"

  ; Деинсталлятор + регистрация в «Программы и компоненты»
  Call WriteUninstallRegistry

  section_done:
SectionEnd

Section /o "$(NAME_SecAutorun)" SEC_AUTORUN
  ; Та же запись, которой управляет галка «Запускать при старте Windows»
  ; в трее лаунчера — конфликтов не будет.
  WriteRegStr HKCU "${RUN_KEY}" "${RUN_VALUE}" '"$INSTDIR\${EXE_NAME}"'
  ; Отметка «выключено» от прежней установки (Диспетчер задач, «Автозагрузка») глушила бы новую запись.
  DeleteRegValue HKCU "${RUN_APPROVED_KEY}" "${RUN_VALUE}"
SectionEnd

Section "$(NAME_SecWinget)" SEC_WINGET
  ; Компонент устанавливает launcher после первого запуска: Winget является
  ; MSIX/App Installer и требует собственной логики регистрации.
  StrCmp $UpdateMode "1" winget_section_done
  FileOpen $0 "$INSTDIR\install-winget.pending" w
  FileWrite $0 "1"
  FileClose $0
  winget_section_done:
SectionEnd

Section /o "$(NAME_SecChoco)" SEC_CHOCO
  ; Launcher запросит UAC только для установки Chocolatey.
  StrCmp $UpdateMode "1" choco_section_done
  FileOpen $0 "$INSTDIR\install-chocolatey.pending" w
  FileWrite $0 "1"
  FileClose $0
  choco_section_done:
SectionEnd

; Состояние галок на странице компонентов. Именно .onGUIInit, а не .onInit:
; NSIS разбирает скрипт линейно, и в .onInit индекс ${SEC_WINGET} ещё не определён
; (секции идут ниже по файлу). В тихом режиме самообновления графики нет и эта
; функция не вызывается — там секции и так ничего не делают (проверка $UpdateMode).
Function Ven4GuiInit
  ; Winget уже стоит — снимаем галку и говорим об этом прямо на странице компонентов.
  ; Раньше проверки не было вообще: секция всегда была отмечена, и страница выглядела
  ; так, будто winget надо ставить заново, — при том что её же описание обещало
  ; «если Winget уже установлен, действие будет безопасно пропущено» (пропускал его
  ; лаунчер, но уже после установки и молча). Секцию не блокируем, но и отмеченная
  ; она ничего не переустановит: лаунчер при установленном winget шаг пропускает.
  Call IsWingetInstalled
  StrCmp $R3 "1" 0 winget_check_done
  SectionSetFlags ${SEC_WINGET} 0
  SectionSetText  ${SEC_WINGET} "$(NAME_SecWingetHas)"
  winget_check_done:
FunctionEnd

; --- Описания секций на странице компонентов ---
LangString DESC_SecMain    ${LANG_RUSSIAN} "Файлы лаунчера, ярлыки и регистрация в «Программы и компоненты». Обязательный компонент."
LangString DESC_SecAutorun ${LANG_RUSSIAN} "Запускать лаунчер автоматически при входе в Windows (значок в трее). Можно изменить позже в настройках лаунчера."
LangString DESC_SecWinget  ${LANG_RUSSIAN} "Установить Winget после первого запуска launcher. Если Winget уже установлен, действие будет безопасно пропущено."
LangString DESC_SecChoco   ${LANG_RUSSIAN} "Установить Chocolatey как дополнительный источник программ. Потребуется отдельное подтверждение UAC."
LangString DESC_SecMain    ${LANG_ENGLISH} "Launcher files, shortcuts and the entry in Apps & features. Required."
LangString DESC_SecAutorun ${LANG_ENGLISH} "Start the launcher automatically when you sign in to Windows (tray icon). You can change this later in the launcher settings."
LangString DESC_SecWinget  ${LANG_ENGLISH} "Install Winget after the launcher starts for the first time. If Winget is already installed, this step is safely skipped."
LangString DESC_SecChoco   ${LANG_ENGLISH} "Install Chocolatey as an additional app source. A separate UAC confirmation will be required."

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SEC_MAIN}    $(DESC_SecMain)
  !insertmacro MUI_DESCRIPTION_TEXT ${SEC_AUTORUN} $(DESC_SecAutorun)
  !insertmacro MUI_DESCRIPTION_TEXT ${SEC_WINGET}  $(DESC_SecWinget)
  !insertmacro MUI_DESCRIPTION_TEXT ${SEC_CHOCO}   $(DESC_SecChoco)
!insertmacro MUI_FUNCTION_DESCRIPTION_END

; ============================================================================
; Деинсталляция
; ============================================================================

; Деинсталлятор говорит на том же языке, что и программы: выбор читается из реестра.
Function un.onInit
  ReadRegStr $R1 HKCU "${LANG_KEY}" "${LANG_VALUE}"
  StrCmp $R1 "en" un_language_english
  StrCmp $R1 "ru" un_language_russian
  StrCmp $LANGUAGE ${LANG_RUSSIAN} un_language_done un_language_english
  un_language_russian:
    StrCpy $LANGUAGE ${LANG_RUSSIAN}
    Goto un_language_done
  un_language_english:
    StrCpy $LANGUAGE ${LANG_ENGLISH}
  un_language_done:
FunctionEnd

Section "Uninstall"
  ; Пользовательские данные — спрашиваем явно и ДО удаления файлов: в данных лежат файлы
  ; «как было» для «Персонализации», и перед их удалением её нужно откатить, пока лаунчер
  ; и клиент ещё на месте. При тихой деинсталляции (/S) по умолчанию НЕ удаляем (/SD IDNO).
  StrCpy $RemoveData "0"
  MessageBox MB_YESNO|MB_ICONQUESTION "$(TEXT_RemoveData)" /SD IDNO IDNO ask_done
    StrCpy $RemoveData "1"
  ask_done:

  ; Закрываем лаунчер и клиент, чтобы файлы и папки не были заняты
  nsExec::Exec 'taskkill /f /im "${EXE_NAME}"'
  Pop $0
  nsExec::Exec 'taskkill /f /im "${CLIENT_EXE}"'
  Pop $0

  ; Клиент работает с правами администратора, и taskkill без них его не закрывает: он продолжал бы
  ; писать в удаляемую папку. Просим закрыть; при тихом удалении (/S) — как раньше, продолжаем.
  client_check:
  Sleep 300
  nsExec::ExecToStack 'cmd /c tasklist /FI "IMAGENAME eq ${CLIENT_EXE}" /NH /FO CSV | find /I "${CLIENT_EXE}"'
  Pop $0
  Pop $1
  StrCmp $0 "0" 0 client_closed
    MessageBox MB_ABORTRETRYIGNORE|MB_ICONEXCLAMATION "$(TEXT_ClientRunning)" /SD IDIGNORE IDRETRY client_check IDIGNORE client_closed
    Abort
  client_closed:

  ; Данные удаляются — сначала вернуть всю «Персонализацию» (тема панели задач, ушки, «Свой Пуск»,
  ; курсоры, обои, экран блокировки, звуки, заставка, их автозапуски), каким всё было до Ven4Tools.
  ; Откат делает клиент (нужны права администратора), лаунчер находит его по своим настройкам.
  ; Не вышло (клиента нет, отказ в запросе прав) — спрашиваем, удалять ли данные; причина в журнале лаунчера.
  StrCmp $RemoveData "1" 0 revert_done
    IfFileExists "$INSTDIR\${EXE_NAME}" 0 revert_done
      StrCpy $0 "3"
      ExecWait '"$INSTDIR\${EXE_NAME}" --revert-personalization' $0
      StrCmp $0 "0" revert_done
      MessageBox MB_YESNO|MB_ICONEXCLAMATION|MB_DEFBUTTON2 "$(TEXT_RevertFailed)" /SD IDYES IDYES revert_done
        StrCpy $RemoveData "0"
  revert_done:
  ; «Ушки Венчика» («Персонализация» клиента) работают копией из профиля и стартуют автозапуском:
  ; без клиента выключить их было бы негде.
  nsExec::Exec 'taskkill /f /im "VenchikEars.exe"'
  Pop $0
  ; Так же «Свой Пуск» (Ven4Start).
  nsExec::Exec 'taskkill /f /im "Ven4Start.exe"'
  Pop $0
  Sleep 500
  Delete "${DATA_DIR}\Personalization\VenchikEars.exe"
  Delete "${DATA_DIR}\Personalization\Ven4Start.exe"
  RMDir "${DATA_DIR}\Personalization"

  ; Файлы лаунчера (включая возможный бэкап незавершённого самообновления)
  Delete "$INSTDIR\${EXE_NAME}"
  Delete "$INSTDIR\${EXE_NAME}.bak"
  Delete "$INSTDIR\${EXE_NAME}.old"
  Delete "$INSTDIR\${EXE_NAME}.new"
  Delete "$INSTDIR\uninstall.exe"
  Delete "$INSTDIR\install-winget.pending"
  Delete "$INSTDIR\install-chocolatey.pending"
  Delete "$INSTDIR\lang\en.json"
  RMDir  "$INSTDIR\lang"

  ; Ярлыки
  Delete "$DESKTOP\${APP_NAME}.lnk"
  Delete "${SM_DIR}\${APP_NAME}.lnk"
  Delete "${SM_DIR}\Удалить ${APP_NAME}.lnk"
  Delete "${SM_DIR}\Uninstall ${APP_NAME}.lnk"
  RMDir "${SM_DIR}"

  ; Реестр: автозапуск, запись в «Программы и компоненты», выбор языка
  DeleteRegValue HKCU "${RUN_KEY}" "${RUN_VALUE}"
  DeleteRegValue HKCU "${RUN_KEY}" "Ven4ToolsEars"
  DeleteRegValue HKCU "${RUN_KEY}" "Ven4ToolsStart"
  ; Продолжение установки после обновления Windows (версия для Windows 10 без обновлений):
  ; обычная сборка эту запись не снимает, а удалённый лаунчер её уже не выполнит.
  DeleteRegValue HKCU "${RUN_KEY}" "Ven4ToolsAfterWindowsUpdate"
  RMDir /r "${DATA_DIR}\Launcher\windows-update"
  Delete "${DATA_DIR}\Launcher\windows-update-pending.txt"
  Delete "${DATA_DIR}\Launcher\windows-update-offer.txt"
  DeleteRegKey   HKCU "${UNINST_KEY}"
  DeleteRegValue HKCU "${LANG_KEY}" "${LANG_VALUE}"
  DeleteRegValue HKCU "${LANG_KEY}" "${UPDATE_RESULT_VALUE}"
  DeleteRegValue HKCU "${LANG_KEY}" "InstallStatsConsent_20261216_1"
  DeleteRegKey /ifempty HKCU "${LANG_KEY}"

  ; Папка установки (удалится, только если пуста — лишнего не трогаем)
  RMDir "$INSTDIR"

  ; Пользовательские данные — по ответу в начале удаления.
  ; Клиент по умолчанию ставится в %LOCALAPPDATA%\Programs\Ven4Tools (до 3.12 — в «Документы»)
  ; или в папку, выбранную в лаунчере,
  ; а не в ${DATA_DIR} — обещать его удаление здесь нельзя: удаляется только то,
  ; что лежит внутри этой папки (клиент — лишь при старой раскладке рядом с лаунчером).
  StrCmp $RemoveData "1" 0 skip_data
    RMDir /r "${DATA_DIR}"
    ; Настройки, закреплённые программы и кэш «Своего Пуска»
    RMDir /r "$LOCALAPPDATA\Ven4Start"
  skip_data:
SectionEnd
