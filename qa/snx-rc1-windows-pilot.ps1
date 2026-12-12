$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$lab = Join-Path $env:RUNNER_TEMP 'snx-rc1-windows-pilot'
$data = Join-Path $lab 'data'
$backup = Join-Path $lab 'backup'
$report = [ordered]@{
  candidate = '1d696e753f1fc80dd92ee3a17877d111935120e7'
  tree = 'e4ab341462b4e10d1c67100af151df9f72247980'
  checks = [ordered]@{}
  status = 'FAIL'
  processes_stopped = $false
}
$script:proc = $null
$ruleGroup = 'SNX-Pilot-' + [guid]::NewGuid().ToString()
function Check([string]$name,[bool]$ok) {
  $report.checks[$name] = $(if ($ok) {'PASS'} else {'FAIL'})
  Write-Host "$name : $($report.checks[$name])"
  if (!$ok) { throw "Check failed: $name" }
}
function Stop-Lab {
  if ($null -ne $script:proc) {
    $script:proc.Refresh()
    if (!$script:proc.HasExited) { Stop-Process -Id $script:proc.Id -Force; $script:proc.WaitForExit(15000) | Out-Null }
    if (!$script:proc.HasExited) { throw 'Pilot process did not stop' }
    $script:proc.Dispose()
    $script:proc = $null
  }
}
function Manifest([string]$dir) {
  @(Get-ChildItem -LiteralPath $dir -File -Recurse -Force | ForEach-Object {
    [pscustomobject]@{ path = [IO.Path]::GetRelativePath($dir,$_.FullName); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
  } | Sort-Object path | ForEach-Object { "$($_.path):$($_.sha256)" }) -join "\n"
}
function Api([string]$path,[string]$method='GET',$body=$null) {
  $args = @{ Uri = "http://127.0.0.1:$port/$path"; Method = $method; Headers = @{ 'X-Api-Key' = $key }; TimeoutSec = 10 }
  if ($null -ne $body) { $args.ContentType='application/json'; $args.Body = ($body | ConvertTo-Json -Depth 15 -Compress) }
  Invoke-RestMethod @args
}
function Start-Lab([string]$root,[string]$expected,[string]$label) {
  $exe=Join-Path $root 'Sonarr.Console.exe'
  $script:proc = Start-Process -FilePath $exe -WorkingDirectory $root -ArgumentList @('/nobrowser',('/data="' + $data + '"')) -PassThru -UseNewEnvironment -RedirectStandardOutput (Join-Path $lab "$label.stdout.log") -RedirectStandardError (Join-Path $lab "$label.stderr.log")
  $status=$null
  for($n=0;$n -lt 90;$n++) {
    $script:proc.Refresh()
    if ($script:proc.HasExited) {throw "Pilot exited during $label"}
    try {$status=Api 'api/v3/system/status';break} catch {Start-Sleep -Seconds 2}
  }
  Check "$label runtime version" ($null -ne $status -and $status.version -eq $expected)
  Check "$label data path" ([IO.Path]::GetFullPath($status.appData) -eq [IO.Path]::GetFullPath($data))
  foreach($path in @('indexer','downloadclient','rootfolder','series')) {
    $result=Api "api/v3/$path"
    Check "$label empty $path" (@($result).Count -eq 0)
  }
  $queue=Api 'api/v3/queue?page=1&pageSize=10'
  Check "$label empty queue" ($queue.totalRecords -eq 0)
}
function Save-Metadata($settings) {
  Api 'api/v5/settings/metadata/1' 'PUT' $settings | Out-Null
}
try {
  if (!(Test-Path -LiteralPath $lab)) {throw 'Expected verified artifact staging directory'}
  $old=Join-Path $lab 'previous/win-x64/net10.0/Sonarr'
  $new=Join-Path $lab 'current/win-x64/net10.0/Sonarr'
  foreach($item in @(@{root=$old;version='5.0.0.8'},@{root=$new;version='5.0.0.9'})) {
    $root=$item.root
    $exe=Join-Path $root 'Sonarr.Console.exe'
    Check "$($item.version) Windows executable" ((Get-Item -LiteralPath $exe).VersionInfo.FileVersion -eq $item.version)
    Check "$($item.version) UI included" (Test-Path -LiteralPath (Join-Path $root 'UI/index.html'))
    foreach($binary in @(Get-ChildItem -LiteralPath $root -Filter '*.exe' -File -Recurse)) {
      New-NetFirewallRule -DisplayName ('SNX pilot '+$binary.Name) -Group $ruleGroup -Direction Outbound -Action Block -Program $binary.FullName -RemoteAddress @('0.0.0.0-126.255.255.255','128.0.0.0-255.255.255.255','::/0') -Profile Any | Out-Null
    }
  }
  Check 'outbound firewall rules installed' (@(Get-NetFirewallRule -Group $ruleGroup).Count -gt 0)
  New-Item -ItemType Directory -Path $data -ErrorAction Stop | Out-Null
  $listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
  $listener.Start()
  $port=$listener.LocalEndpoint.Port
  $listener.Stop()
  $key=[guid]::NewGuid().ToString('N')
  $config="<Config><BindAddress>127.0.0.1</BindAddress><Port>$port</Port><EnableSsl>False</EnableSsl><LaunchBrowser>False</LaunchBrowser><AuthenticationMethod>Forms</AuthenticationMethod><AuthenticationRequired>DisabledForLocalhost</AuthenticationRequired><ApiKey>$key</ApiKey><AnalyticsEnabled>False</AnalyticsEnabled><UpdateAutomatically>False</UpdateAutomatically><Branch>snx-pilot</Branch><InstanceName>Sonarr SNX isolated pilot</InstanceName></Config>"
  [IO.File]::WriteAllText((Join-Path $data 'config.xml'),$config,[Text.UTF8Encoding]::new($false))
  Start-Lab $old '5.0.0.8' 'baseline'
  $settings=Api 'api/v5/settings/metadata'
  Check 'default flags disabled' (!$settings.enableAnimeAiringIntegration -and !$settings.enableAnimeAiringRecoverySearch)
  $settings.automaticAnimeAiringTvdbIds='12345'
  Save-Metadata $settings
  Check 'baseline setting saved' ((Api 'api/v5/settings/metadata').automaticAnimeAiringTvdbIds -eq '12345')
  Stop-Lab
  Copy-Item -LiteralPath $data -Destination $backup -Recurse
  $baselineManifest=Manifest $data
  Check 'backup exact' ($baselineManifest -ceq (Manifest $backup))
  Start-Lab $new '5.0.0.9' 'upgrade'
  $settings=Api 'api/v5/settings/metadata'
  Check 'upgrade preserves settings' ($settings.automaticAnimeAiringTvdbIds -eq '12345' -and !$settings.enableAnimeAiringIntegration -and !$settings.enableAnimeAiringRecoverySearch)
  $invalid=($settings | ConvertTo-Json -Depth 15 | ConvertFrom-Json)
  $invalid.automaticAnimeAiringTvdbIds='12345;12345'
  $http=Invoke-WebRequest -Uri "http://127.0.0.1:$port/api/v5/settings/metadata/1" -Method Put -Headers @{'X-Api-Key'=$key} -ContentType 'application/json' -Body ($invalid | ConvertTo-Json -Compress) -SkipHttpErrorCheck -TimeoutSec 10
  Check 'invalid mapping rejected' ($http.StatusCode -eq 400 -and (Api 'api/v5/settings/metadata').automaticAnimeAiringTvdbIds -eq '12345')
  $settings.enableAnimeAiringIntegration=$true
  Save-Metadata $settings
  Check 'enable persisted' ((Api 'api/v5/settings/metadata').enableAnimeAiringIntegration -eq $true)
  $settings.enableAnimeAiringIntegration=$false
  Save-Metadata $settings
  Check 'disable persisted' ((Api 'api/v5/settings/metadata').enableAnimeAiringIntegration -eq $false)
  $ui=Invoke-WebRequest -Uri "http://127.0.0.1:$port/" -Headers @{'X-Api-Key'=$key} -TimeoutSec 10
  Check 'UI response' ($ui.StatusCode -eq 200)
  $uiSettings=Api 'api/v3/config/ui'
  $uiSettings.uiLanguage=12
  Api 'api/v3/config/ui/1' 'PUT' $uiSettings | Out-Null
  $strings=(Api 'api/v5/localization').strings
  $expected=Get-Content -LiteralPath (Join-Path $new 'Localization/Core/pl.json') -Raw -Encoding utf8 | ConvertFrom-Json
  $keys=@($expected.PSObject.Properties | Where-Object Name -like 'Snx*')
  Check 'Polish nine runtime strings' ($keys.Count -eq 9 -and @($keys | Where-Object { $strings.($_.Name) -cne $_.Value }).Count -eq 0)
  Stop-Lab
  Start-Lab $new '5.0.0.9' 'restart'
  Check 'settings survive restart' ((Api 'api/v5/settings/metadata').automaticAnimeAiringTvdbIds -eq '12345' -and !(Api 'api/v5/settings/metadata').enableAnimeAiringIntegration)
  Stop-Lab
  Remove-Item -LiteralPath $data -Recurse -Force
  Copy-Item -LiteralPath $backup -Destination $data -Recurse
  Check 'rollback restore exact' ($baselineManifest -ceq (Manifest $data))
  Start-Lab $old '5.0.0.8' 'rollback'
  Check 'rollback settings' ((Api 'api/v5/settings/metadata').automaticAnimeAiringTvdbIds -eq '12345' -and !(Api 'api/v5/settings/metadata').enableAnimeAiringIntegration)
  Stop-Lab
  $report.status='PASS'
} finally {
  try {Stop-Lab; $report.processes_stopped=$true} finally {
    Get-NetFirewallRule -Group $ruleGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
    $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $lab 'pilot-evidence.json') -Encoding utf8
  }
}
