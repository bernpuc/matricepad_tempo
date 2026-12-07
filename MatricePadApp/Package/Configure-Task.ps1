# Configure-Task.ps1
# Hardens the MatricePadApp scheduled task's settings after Installer.nsi has
# created it with `schtasks /Create /SC ONLOGON` (which can't express any of
# this). Run elevated -- the installer runs it from its own elevated context;
# to repair an existing install by hand:
#
#   powershell -ExecutionPolicy Bypass -File Configure-Task.ps1
#
# What it changes, and why (see docs/spec-installer.md §4):
#   - ExecutionTimeLimit = 0 (unlimited). schtasks' default is 72 hours, after
#     which Task Scheduler force-kills the companion with no log line and never
#     starts it again until the next logon.
#   - The at-logon trigger also repeats every 5 minutes, indefinitely, with
#     MultipleInstances = IgnoreNew. While the companion is running each
#     repetition is a no-op; if it has died (crash, hang watchdog exit, killed)
#     it is back within 5 minutes. Task Scheduler's own "restart on failure"
#     is NOT a substitute: it only covers failures to launch, not a process
#     that exits non-zero.
#   - Runs on battery and keeps running if the machine switches to battery.
#   - StartWhenAvailable, so a missed start is caught up.

param(
    [string]$TaskName = 'MatricePadApp'
)

$ErrorActionPreference = 'Stop'

$task = Get-ScheduledTask -TaskName $TaskName

$repetition = (New-ScheduledTaskTrigger -Once -At (Get-Date) `
    -RepetitionInterval (New-TimeSpan -Minutes 5)).Repetition
foreach ($trigger in $task.Triggers) {
    $trigger.Repetition = $repetition
}

$task.Settings = New-ScheduledTaskSettingsSet `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -MultipleInstances IgnoreNew `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -StartWhenAvailable

$task | Set-ScheduledTask | Out-Null
Write-Output "Configured scheduled task '$TaskName'."
