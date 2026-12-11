; Installer.nsi
; NSIS installer for the Matrice Pad Tempo Companion Windows App.
; Usage locally: makensis -DVERSION=1.0.0 Installer.nsi
; In CI: makensis -DVERSION=%VERSION% Installer.nsi
;
; Unlike the other NSIS installers in this developer's other projects
; (InvoicingApp, HeatingOilTracker, BookChat), this one has no directory
; picker or shortcuts -- it registers a Task Scheduler "at logon" entry
; instead, per docs/spec-installer.md. Published self-contained (see
; build-installer.ps1), so there is no .NET runtime prerequisite to check.

!define APP_PUBLISHER "Matrice Technologies, Inc."
!define APP_NAME "Matrice Pad Tempo Companion"
!define TASK_NAME "MatricePadApp"
!define EXE_NAME "MatricePadApp.exe"
!define UPDATER_EXE_NAME "MatricePadApp.FirmwareUpdater.exe"
!define UPDATER_DIR_NAME "FirmwareUpdater"
!define START_MENU_DIR "$SMPROGRAMS\${APP_NAME}"
!define INSTALL_DIR_NAME "MatricePad"
!ifndef VERSION
  !define VERSION "1.0.0"
!endif
!define INSTALLER_EXE "${APP_NAME} ${VERSION} Installer.exe"
!define PUBLISH_DIR "..\publish\win-x64" ; relative to this .nsi file -- see build-installer.ps1
!define UPDATER_PUBLISH_DIR "..\..\MatricePadApp.FirmwareUpdater\publish\win-x64" ; see build-installer.ps1

; The installer needs elevation to register the scheduled task and write to
; Program Files. The app itself runs at logon with no elevation (RL LIMITED
; below).
RequestExecutionLevel admin

; Branding: app.ico is the 150x150 black "M" monogram (Assets/matrice tech
; logo instagram.jpg), converted to a multi-resolution ICO. header.bmp is the
; white "MATRICE TECHNOLOGIES" wordmark (Assets/MATRICE-LOGO-WHITE-ALT23.png,
; originally transparent) composited onto matching black at 150x57, the
; standard MUI header-banner size -- see scratchpad/Convert-ImageToIco.ps1
; used to generate both from the source assets.
!include "MUI2.nsh"
!define MUI_ICON "..\Assets\app.ico"
!define MUI_UNICON "..\Assets\app.ico"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_BITMAP "..\Assets\header.bmp"
!define MUI_HEADERIMAGE_RIGHT

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APP_NAME}"
VIAddVersionKey "CompanyName" "${APP_PUBLISHER}"
VIAddVersionKey "FileDescription" "${APP_NAME} Installer"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "${APP_PUBLISHER}"

Name "${APP_NAME} ${VERSION}"
OutFile "${INSTALLER_EXE}"
InstallDir "$PROGRAMFILES64\${INSTALL_DIR_NAME}"

; No directory picker -- fixed install location per docs/spec-installer.md §5.
; Still routed through the MUI page macro (not the old-style `Page instfiles`)
; so the branded header banner renders on it.
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

Section "Install"
  ; Stop any running instance and remove any existing scheduled task first, so
  ; re-running this installer over an existing install behaves as an upgrade
  ; (there is no WiX-style MajorUpgrade/UpgradeCode equivalent here).
  nsExec::ExecToLog 'taskkill /F /IM "${EXE_NAME}"'
  Pop $0
  nsExec::ExecToLog 'taskkill /F /IM "${UPDATER_EXE_NAME}"'
  Pop $0
  nsExec::ExecToLog 'schtasks /Delete /TN "${TASK_NAME}" /F'
  Pop $0

  SetOutPath "$INSTDIR"

  ; appsettings.json is fully installer-managed and overwritten on every
  ; install/upgrade below, so new default keys always reach existing installs
  ; (see MatricePadApp/Program.cs). Back up whatever the pre-upgrade file had
  ; before overwriting it -- MatricePadApp reads this backup on next launch
  ; to pull forward just the one field actually meant to be user-overridable
  ; (ComPort) into appsettings.local.json, an override layer this installer
  ; never writes to directly. (A straight file copy into appsettings.local.json
  ; would be wrong here: .NET's config system merges JSON arrays across
  ; providers by index rather than replacing them, so a stale full-file copy
  ; would silently keep pinning old array entries, e.g. VoiceCallProcessNames,
  ; even after future updates change appsettings.json's shipped defaults.)
  IfFileExists "$INSTDIR\appsettings.json" backup_copy backup_done
  backup_copy:
    CopyFiles /SILENT "$INSTDIR\appsettings.json" "$INSTDIR\appsettings.upgrade-backup.json"
  backup_done:

  ; appsettings.Development.json is a dev-only artifact, not shipped.
  File /r /x "appsettings.Development.json" "${PUBLISH_DIR}\*.*"

  ; Run the appsettings.upgrade-backup.json -> appsettings.local.json ComPort
  ; migration now, synchronously, while still elevated (this installer's own
  ; token) -- MatricePadApp itself always runs unelevated afterward and can't
  ; write into $INSTDIR (standard Program Files ACLs deny Users write access),
  ; so this is the only point where it can actually succeed. See
  ; MatricePadApp/Program.cs for the migration logic itself.
  nsExec::ExecToLog '"$INSTDIR\${EXE_NAME}" --migrate-appsettings'
  Pop $0

  ; End-user README (not part of dotnet publish output -- lives at the
  ; MatricePadApp project root) so anyone who stumbles on the running process
  ; or the install folder can find out what it is and how to stop it. Always
  ; overwritten -- it's not user-editable state.
  File "..\README.md"

  ; Firmware Updater: a separate self-contained publish output, kept in its
  ; own subfolder so its dependency DLLs never collide with MatricePadApp's
  ; own publish output (both are independently-published .NET apps). Always
  ; overwritten -- it has no user-editable state of its own.
  SetOutPath "$INSTDIR\${UPDATER_DIR_NAME}"
  File /r "${UPDATER_PUBLISH_DIR}\*.*"
  SetOutPath "$INSTDIR"

  ; Start Menu shortcut -- unlike MatricePadApp itself (no shortcut, no
  ; visible UI, runs silently at logon per docs/spec-installer.md §4), the
  ; Updater is something the user needs to actively find and launch. See
  ; docs/spec-firmwareUpdater.md §8.
  CreateDirectory "${START_MENU_DIR}"
  ; v1.1.0 named the Updater's shortcut "Check Firmware Version"; upgrades
  ; never removed it, leaving two shortcuts to the same tool.
  Delete "${START_MENU_DIR}\Check Firmware Version.lnk"
  CreateShortcut "${START_MENU_DIR}\Matrice Pad Tempo Firmware Updater.lnk" "$INSTDIR\${UPDATER_DIR_NAME}\${UPDATER_EXE_NAME}"

  ; The user-facing off switch. The scheduled task relaunches the companion
  ; every 5 minutes, so ending it in Task Manager doesn't stick; these write/
  ; remove a per-user "stopped" marker instead (see Lifecycle/CompanionControl.cs).
  ; No admin rights needed to use them.
  CreateShortcut "${START_MENU_DIR}\Stop Matrice Pad Tempo Companion.lnk" "$INSTDIR\${EXE_NAME}" "--stop"
  CreateShortcut "${START_MENU_DIR}\Start Matrice Pad Tempo Companion.lnk" "$INSTDIR\${EXE_NAME}" "--start"

  ; Installing (or upgrading) means the user wants it running: clear any
  ; earlier "Stop" so the launch at the end of this section isn't a no-op.
  Delete "$APPDATA\MatricePad\stopped"

  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${TASK_NAME}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${TASK_NAME}" "UninstallString" "$INSTDIR\Uninstall.exe"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${TASK_NAME}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${TASK_NAME}" "Publisher" "${APP_PUBLISHER}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${TASK_NAME}" "InstallLocation" "$INSTDIR"
  WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${TASK_NAME}" "NoModify" 1
  WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${TASK_NAME}" "NoRepair" 1

  WriteRegStr HKLM "Software\${TASK_NAME}" "InstallPath" "$INSTDIR"

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; Register the scheduled task: current interactive user, at-logon trigger,
  ; least privilege (the app needs no admin rights at runtime -- only this
  ; installer, running elevated, needs it to register the task itself).
  nsExec::ExecToLog 'schtasks /Create /TN "${TASK_NAME}" /TR "\"$INSTDIR\${EXE_NAME}\"" /SC ONLOGON /RL LIMITED /F'
  Pop $0

  ; schtasks /Create can't set these, and its defaults are wrong for an
  ; always-on companion: a 72-hour execution time limit (Task Scheduler
  ; force-kills it after 3 days and never restarts it), no recovery after a
  ; crash, and no running on battery. Configure-Task.ps1 removes the time
  ; limit and adds a 5-minute repeat with IgnoreNew so a dead companion is
  ; back within 5 minutes -- see the script for details. Also copied into
  ; $INSTDIR so an existing install can be repaired by hand.
  File "Configure-Task.ps1"
  nsExec::ExecToLog 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$INSTDIR\Configure-Task.ps1" -TaskName "${TASK_NAME}"'
  Pop $0

  ; Launch immediately via the task itself (not a raw Exec) so it runs under
  ; the task's own least-privilege context rather than inheriting this
  ; elevated installer's admin token -- gets it running for the current
  ; session without requiring a fresh logon.
  nsExec::ExecToLog 'schtasks /Run /TN "${TASK_NAME}"'
  Pop $0
SectionEnd

Section "Uninstall"
  nsExec::ExecToLog 'taskkill /F /IM "${EXE_NAME}"'
  Pop $0
  nsExec::ExecToLog 'taskkill /F /IM "${UPDATER_EXE_NAME}"'
  Pop $0
  nsExec::ExecToLog 'schtasks /Delete /TN "${TASK_NAME}" /F'
  Pop $0

  ; Start Menu shortcut lives under $SMPROGRAMS, outside $INSTDIR -- the
  ; RMDir /r below doesn't reach it, needs its own removal.
  RMDir /r "${START_MENU_DIR}"

  ; Give the OS a moment to release the just-killed process's file handles
  ; before deleting -- taskkill returning doesn't guarantee handles are freed
  ; instantly.
  Sleep 500

  ; Log files under %APPDATA%\MatricePad\logs\ are outside $INSTDIR and
  ; deliberately left in place, per docs/spec-installer.md §9.
  ;
  ; /REBOOTOK: if something still has a handle open on $INSTDIR or a file in
  ; it -- most commonly File Explorer, which holds a directory handle just
  ; from having it open for browsing, not from any file being in use -- RMDir
  ; can otherwise silently fail to remove the directory. /REBOOTOK schedules
  ; the leftover removal for next reboot instead of abandoning it.
  RMDir /r /REBOOTOK "$INSTDIR"

  DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${TASK_NAME}"
  DeleteRegKey HKLM "Software\${TASK_NAME}"
SectionEnd
