# Install the uWatchTube NAS watchdog on the Windows NAS.
# Requires an elevated PowerShell session (Run as Administrator).
# The Mac cannot elevate on Windows; run this from RDP/PowerShell once.
$ErrorActionPreference = "Stop"
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  Write-Error "Run this script as Administrator."
  exit 1
}
$Root = "C:\ProgramData\uWatchTube"
$Source = Join-Path $PSScriptRoot "nas-watchdog.ps1"
$Target = Join-Path $Root "nas-watchdog.ps1"
New-Item -ItemType Directory -Force -Path $Root | Out-Null
Copy-Item $Source $Target -Force

if (-not [System.Diagnostics.EventLog]::SourceExists("uWatchTube-NAS")) {
  New-EventLog -LogName Application -Source "uWatchTube-NAS"
}

$action = New-ScheduledTaskAction -Execute "powershell.exe" -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$Target`""
$trigger = New-ScheduledTaskTrigger -AtStartup
$repeat = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 2) -RepetitionDuration ([TimeSpan]::FromDays(9999))
$principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 5)
Register-ScheduledTask -TaskName "uWatchTube-NAS-Watchdog" -Action $action -Trigger @($trigger, $repeat) -Principal $principal -Settings $settings -Force | Out-Null

Write-Host "Installed. Running one verification pass..."
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File $Target
$task = Get-ScheduledTask -TaskName "uWatchTube-NAS-Watchdog"
Write-Host ("Task state: " + $task.State)
Write-Host ("Log: " + (Join-Path $Root "nas-watchdog.log"))
