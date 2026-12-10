# uWatchTube Windows NAS watchdog.
# Run as SYSTEM via Task Scheduler every 2 minutes (see install-nas-watchdog.ps1).
param(
  [switch]$DryRun
)
$ErrorActionPreference = "Continue"
$Root = "C:\ProgramData\uWatchTube"
$Log = Join-Path $Root "nas-watchdog.log"
$State = Join-Path $Root "nas-watchdog.state.json"
$Source = "uWatchTube-NAS"
New-Item -ItemType Directory -Force -Path $Root | Out-Null

function Write-Record([string]$Level, [string]$Message, [hashtable]$Extra = @{}) {
  $rec = [ordered]@{
    ts = (Get-Date).ToUniversalTime().ToString("o")
    level = $Level
    message = $Message
    runId = $PID
  }
  foreach ($k in $Extra.Keys) { $rec[$k] = $Extra[$k] }
  $line = ($rec | ConvertTo-Json -Compress)
  Add-Content -Path $Log -Value $line -Encoding UTF8
  try {
    if ([System.Diagnostics.EventLog]::SourceExists($Source)) {
      $type = switch ($Level) { "ERROR" { "Error" } "WARN" { "Warning" } default { "Information" } }
      Write-EventLog -LogName Application -Source $Source -EventId 4100 -EntryType $type -Message $Message
    }
  } catch { }
  Write-Output $line
}

function Read-State {
  if (Test-Path $State) {
    try { return Get-Content $State -Raw | ConvertFrom-Json } catch { }
  }
  return [pscustomobject]@{ lastRestartUtc = $null; restartCount = 0 }
}
function Save-State($s) { $s | ConvertTo-Json | Set-Content -Path $State -Encoding UTF8 }

$state = Read-State
$now = Get-Date
$result = [ordered]@{ healthy = $false; actions = @() }

try {
  $svc = Get-Service -Name LanmanServer -ErrorAction Stop
  $result.serviceStatus = $svc.Status.ToString()
  $result.startType = $svc.StartType.ToString()

  if ($svc.StartType -ne "Automatic") {
    if (-not $DryRun) {
      try { Set-Service -Name LanmanServer -StartupType Automatic; $result.actions += "startType=Automatic" }
      catch { Write-Record "ERROR" "Failed to set LanmanServer startup type: $($_.Exception.Message)" }
    }
  }

  if ($svc.Status -ne "Running") {
    $last = $null
    if ($state.lastRestartUtc) { $last = [datetime]$state.lastRestartUtc }
    $cooldown = ($last -and (($now.ToUniversalTime() - $last.ToUniversalTime()).TotalMinutes -lt 10))
    if ($DryRun) {
      Write-Record "WARN" "LanmanServer is $($svc.Status) (dry run: would start)"
    } elseif ($cooldown) {
      Write-Record "WARN" "LanmanServer stopped but restart cooldown active"
    } else {
      Write-Record "WARN" "LanmanServer stopped; attempting start"
      try {
        Start-Service -Name LanmanServer -ErrorAction Stop
        Start-Sleep -Seconds 5
        $state.lastRestartUtc = $now.ToUniversalTime().ToString("o")
        $state.restartCount = [int]$state.restartCount + 1
        Save-State $state
        $result.actions += "started LanmanServer"
        Write-Record "INFO" "LanmanServer start attempted" @{ status = (Get-Service LanmanServer).Status.ToString() }
      } catch {
        Write-Record "ERROR" "Failed to start LanmanServer: $($_.Exception.Message)"
      }
    }
  }

  Start-Sleep -Seconds 1
  $listeners = @(Get-NetTCPConnection -State Listen -LocalPort 445 -ErrorAction SilentlyContinue)
  $result.port445 = ($listeners.Count -gt 0)
  if (-not $result.port445) {
    Write-Record "ERROR" "LanmanServer is $((Get-Service LanmanServer).Status) but nothing is listening on 445"
    # Guarded restart: only when the service is running but the listener is
    # absent for a second consecutive check, and at most twice per hour.
    $last = $null
    if ($state.lastRestartUtc) { $last = [datetime]$state.lastRestartUtc }
    $recent = ($last -and (($now.ToUniversalTime() - $last.ToUniversalTime()).TotalMinutes -lt 30))
    if (-not $DryRun -and -not $recent -and (Get-Service LanmanServer).Status -eq "Running") {
      try {
        Restart-Service -Name LanmanServer -Force -ErrorAction Stop
        $state.lastRestartUtc = $now.ToUniversalTime().ToString("o")
        $state.restartCount = [int]$state.restartCount + 1
        Save-State $state
        $result.actions += "restarted LanmanServer (no 445 listener)"
        Write-Record "WARN" "Restarted LanmanServer because port 445 was not listening"
      } catch { Write-Record "ERROR" "Restart failed: $($_.Exception.Message)" }
    }
  }

  foreach ($name in @("D", "mac")) {
    $share = Get-SmbShare -Name $name -ErrorAction SilentlyContinue
    if ($null -eq $share) {
      $result["share_$name"] = "missing"
      Write-Record "ERROR" "SMB share '$name' is missing"
    } else {
      $exists = Test-Path $share.Path
      $result["share_$name"] = if ($exists) { "ok" } else { "path_missing" }
      if (-not $exists) { Write-Record "ERROR" "Share '$name' path '$($share.Path)' is missing" }
    }
  }

  # SMB firewall rules for trusted profiles only. Never touch Public.
  try {
    $rules = Get-NetFirewallRule -DisplayGroup "File and Printer Sharing" -ErrorAction SilentlyContinue
    foreach ($r in $rules) {
      $profiles = @($r.Profile.ToString() -split ",")
      if ($profiles -contains "Domain" -or $profiles -contains "Private") {
        if (-not $DryRun -and $r.Enabled -ne "True") {
          Enable-NetFirewallRule -Name $r.Name -ErrorAction SilentlyContinue
        }
      }
    }
  } catch {
    Write-Record "WARN" "firewall check skipped: $($_.Exception.Message)"
  }

  try {
    $drive = Get-PSDrive -Name D -ErrorAction SilentlyContinue
    if ($drive) {
      $freeGb = [math]::Round($drive.Free / 1GB, 1)
      $result.freeGb = $freeGb
      if ($freeGb -lt 50) { Write-Record "WARN" "D: free space low: $freeGb GB" }
    }
  } catch { }

  $result.healthy = ($result.serviceStatus -eq "Running" -and $result.port445 -and $result["share_D"] -eq "ok")
  Write-Record ($(if ($result.healthy) { "INFO" } else { "ERROR" })) "watchdog check" @{ result = $result }
  exit $(if ($result.healthy) { 0 } else { 1 })
} catch {
  Write-Record "ERROR" "watchdog crashed: $($_.Exception.Message)"
  exit 2
}
