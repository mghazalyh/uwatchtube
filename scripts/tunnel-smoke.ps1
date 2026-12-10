#!/usr/bin/env pwsh
# Verifies a public uWatchTube origin (zrok or any reverse tunnel).
# Usage: .\scripts\tunnel-smoke.ps1 -PublicBaseUrl https://xyz.zrok.io
param([Parameter(Mandatory = $true)][string]$PublicBaseUrl)
$ErrorActionPreference = "Stop"
$base = $PublicBaseUrl.TrimEnd('/')
$fail = 0
function Check($name, $cond, $detail) {
  if ($cond) { Write-Host "PASS $name" } else { Write-Host "FAIL $name : $detail"; $script:fail++ }
}

try { $root = Invoke-WebRequest "$base/" -UseBasicParsing; Check "GET /" ($root.StatusCode -eq 200) $root.StatusCode }
catch { Check "GET /" $false $_ }

try { $h = Invoke-RestMethod "$base/api/v1/health"; Check "GET health" ($h.status -eq 'healthy') ($h | ConvertTo-Json -Compress) }
catch { Check "GET health" $false $_ }

try { $r = Invoke-WebRequest "$base/api/v1/channels" -UseBasicParsing; Check "GET channels" ($r.StatusCode -eq 200) $r.StatusCode }
catch { Check "GET channels" $false $_ }

try { $r = Invoke-WebRequest "$base/api/v1/videos?page=1&pageSize=5" -UseBasicParsing; Check "GET videos" ($r.StatusCode -eq 200) $r.StatusCode }
catch { Check "GET videos" $false $_ }

try {
  $videos = Invoke-RestMethod "$base/api/v1/videos?page=1&pageSize=30&sort=publishedAt&direction=desc"
  $first = $videos.items | Select-Object -First 1
  if ($null -eq $first) { Write-Host "SKIP thumbnail/range (empty library)" }
  else {
    $t = Invoke-WebRequest "$base/api/v1/videos/$($first.id)/thumbnail" -UseBasicParsing
    Check "GET thumbnail" ($t.StatusCode -eq 200 -and $t.Headers['Content-Type'] -like 'image/*') ($t.StatusCode.ToString() + ' ' + $t.Headers['Content-Type'])
    $req = [Net.HttpWebRequest]::Create("$base/api/v1/videos/$($first.id)/stream")
    $req.AddRange(0, 65535)
    try {
      $resp = $req.GetResponse()
      $len = $resp.ContentLength
      $ar = $resp.Headers['Accept-Ranges']; $cr = $resp.Headers['Content-Range']
      # Server clamps the range to the file size; validate shape + consistency.
      $m = [regex]::Match($cr, '^bytes 0-(\d+)/(\d+)$')
      $ok = ([int]$resp.StatusCode -eq 206) -and ($ar -eq 'bytes') -and $m.Success -and ([long]$m.Groups[2].Value -gt 0) -and ($len -eq ([long]$m.Groups[1].Value + 1))
      Check "Range stream 206" $ok ([int]$resp.StatusCode + " ar=$ar cr=$cr len=$len")
      $resp.Close()
    } catch [Net.WebException] {
      $s = $_.Exception.Response; Check "Range stream 206" $false ("HTTP " + ($s | ForEach-Object { [int]$_.StatusCode }))
    }
  }
} catch { Check "thumbnail/range" $false $_ }

if ($fail -gt 0) { Write-Host "$fail tunnel checks FAILED"; exit 1 }
Write-Host "Tunnel smoke passed"
