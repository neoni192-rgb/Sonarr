$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$lab = Join-Path $env:RUNNER_TEMP 'snx-rc1-windows-pilot'
$data = Join-Path $lab 'data'
$backup = Join-Path $lab 'backup'
$report = [ordered]@{
  candidate = '1d696e753f1fc80dd92ee3a17877d111935120e7'
  tree = 'e4ab341462b4e10d1c67100af151df9f72247980'
  upstream = '03f822c78293981e6e1459fbce59d11476b2107f'
  schemas = [ordered]@{}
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
  $report.schemas[$label] = [ordered]@{ migration=$status.migrationVersion; database=[string]$status.databaseType; version=$status.version }
  Check "$label SQLite" ([string]$status.databaseType -eq "SQLite")
  Check "$label data path" ([IO.Path]::GetFullPath($status.appData) -eq [IO.Path]::GetFullPath($data))
  foreach($path in @('indexer','downloadclient','rootfolder','series')) {
    $result=Api "api/v3/$path"
    Check "$label empty $path" ($null -eq $result -or @($result).Count -eq 0)
  }
  $queue=Api 'api/v3/queue?page=1&pageSize=10'
  Check "$label empty queue" ($queue.totalRecords -eq 0)
}
function Save-Metadata($settings) {
  Api 'api/v5/settings/metadata/1' 'PUT' $settings | Out-Null
}
try {
  if (!(Test-Path -LiteralPath $lab)) {throw 'Expected verified artifact staging directory'}
  $oldExe=@(Get-ChildItem -LiteralPath (Join-Path $lab 'upstream') -Filter 'Sonarr.Console.exe' -File -Recurse)
  Check 'unique official console executable' ($oldExe.Count -eq 1)
  $old=$oldExe[0].Directory.FullName
  $managed=Join-Path $lab 'managed'
  $new=Join-Path $managed 'bin'
  New-Item -ItemType Directory -Path $managed | Out-Null
  Copy-Item -LiteralPath (Join-Path $lab 'current/win-x64/net10.0/Sonarr') -Destination $new -Recurse
  $package=@'
PackageVersion=5.0.0.9-snx-rc1
PackageAuthor=NeoniX
UpdateMethod=External
UpdateMethodMessage=Managed by SNX; use the verified fork package.
Branch=snx-v5
'@
  [IO.File]::WriteAllText((Join-Path $managed 'package_info'),$package,[Text.UTF8Encoding]::new($false))
  foreach($item in @(@{root=$old;version='5.0.0.3041'},@{root=$new;version='5.0.0.9'})) {
    $root=$item.root
    $exe=Join-Path $root 'Sonarr.Console.exe'
    Check "$($item.version) Windows executable" ((Get-Item -LiteralPath $exe).VersionInfo.FileVersion -eq $item.version)
    Check "$($item.version) UI included" (Test-Path -LiteralPath (Join-Path $root 'UI/index.html'))
    foreach($binary in @(Get-ChildItem -LiteralPath $root -Filter '*.exe' -File -Recurse)) {
      New-NetFirewallRule -DisplayName ('SNX pilot '+$binary.Name) -Group $ruleGroup -Direction Outbound -Action Block -Program $binary.FullName -RemoteAddress Any -Profile Any | Out-Null
    }
  }
  Check 'outbound firewall rules installed' (@(Get-NetFirewallRule -Group $ruleGroup).Count -gt 0)
  New-Item -ItemType Directory -Path $data -ErrorAction Stop | Out-Null
  $listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
  $listener.Start()
  $port=$listener.LocalEndpoint.Port
  $listener.Stop()
  $key=[guid]::NewGuid().ToString('N')
  $config="<Config><BindAddress>127.0.0.1</BindAddress><Port>$port</Port><EnableSsl>False</EnableSsl><LaunchBrowser>False</LaunchBrowser><AuthenticationMethod>Forms</AuthenticationMethod><AuthenticationRequired>DisabledForLocalhost</AuthenticationRequired><ApiKey>$key</ApiKey><AnalyticsEnabled>False</AnalyticsEnabled><UpdateAutomatically>False</UpdateAutomatically><UpdateMechanism>BuiltIn</UpdateMechanism><Branch>develop</Branch><InstanceName>Sonarr SNX isolated pilot</InstanceName></Config>"
  [IO.File]::WriteAllText((Join-Path $data 'config.xml'),$config,[Text.UTF8Encoding]::new($false))
  Start-Lab $old '5.0.0.3041' 'baseline'
  $settings=Api 'api/v5/settings/metadata'
  Check 'baseline has no SNX settings' ($null -eq $settings.PSObject.Properties['enableAnimeAiringIntegration'])
  $settings.preferredMetadataLanguage=12
  Save-Metadata $settings
  Check 'baseline language saved' ((Api 'api/v5/settings/metadata').preferredMetadataLanguage -eq 12)
  Api 'api/v3/tag' 'POST' @{label='snx-migration-fixture'} | Out-Null
  $tags=@(Api 'api/v3/tag')
  Check 'baseline synthetic tag saved' ($tags.Count -eq 1 -and $tags[0].label -eq 'snx-migration-fixture')
  $tagId=$tags[0].id
  $profiles=@(Api 'api/v3/qualityprofile' | Sort-Object id | ForEach-Object {"$($_.id):$($_.name)"}) -join '|'
  Check 'baseline quality profiles exist' (![string]::IsNullOrWhiteSpace($profiles))
  Stop-Lab
  Copy-Item -LiteralPath $data -Destination $backup -Recurse
  $baselineManifest=Manifest $data
  Check 'backup exact' ($baselineManifest -ceq (Manifest $backup))
  Start-Lab $new '5.0.0.9' 'upgrade'
  $settings=Api 'api/v5/settings/metadata'
  Check 'schema version unchanged' ($report.schemas.upgrade.migration -eq $report.schemas.baseline.migration)
  Check 'legacy metadata language preserved' ($settings.preferredMetadataLanguage -eq 12)
  Check 'new SNX flags default off' (!$settings.enableAnimeAiringIntegration -and !$settings.enableAnimeAiringRecoverySearch -and [string]::IsNullOrEmpty($settings.automaticAnimeAiringTvdbIds) -and [string]::IsNullOrEmpty($settings.reviewedAnimeAiringMappings))
  $tags=@(Api 'api/v3/tag')
  Check 'legacy tag and identity preserved' ($tags.Count -eq 1 -and $tags[0].id -eq $tagId -and $tags[0].label -eq 'snx-migration-fixture')
  Check 'quality profiles preserved' ($profiles -ceq (@(Api 'api/v3/qualityprofile' | Sort-Object id | ForEach-Object {"$($_.id):$($_.name)"}) -join '|'))
  $hostConfig=Api 'api/v3/config/host'
  Check 'native external update policy' ([string]$hostConfig.updateMechanism -in @('external','10') -and $hostConfig.branch -eq 'snx-v5' -and !$hostConfig.updateAutomatically)
  $settings.automaticAnimeAiringTvdbIds='12345'
  Save-Metadata $settings
  Check 'SNX scope saved' ((Api 'api/v5/settings/metadata').automaticAnimeAiringTvdbIds -eq '12345')
  Save-Metadata @{id=1;preferredMetadataLanguage=12}
  Check 'legacy settings client preserves SNX scope' ((Api 'api/v5/settings/metadata').automaticAnimeAiringTvdbIds -eq '12345')
  $settings=Api 'api/v5/settings/metadata'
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
  Start-Lab $old '5.0.0.3041' 'rollback'
  $legacy=Api 'api/v5/settings/metadata'
  Check 'rollback legacy language and API' ($legacy.preferredMetadataLanguage -eq 12 -and $null -eq $legacy.PSObject.Properties['enableAnimeAiringIntegration'])
  $tags=@(Api 'api/v3/tag')
  Check 'rollback legacy tag' ($tags.Count -eq 1 -and $tags[0].id -eq $tagId -and $tags[0].label -eq 'snx-migration-fixture')
  Check 'rollback quality profiles' ($profiles -ceq (@(Api 'api/v3/qualityprofile' | Sort-Object id | ForEach-Object {"$($_.id):$($_.name)"}) -join '|'))
  Check 'rollback schema version' ($report.schemas.rollback.migration -eq $report.schemas.baseline.migration)
  $hostConfig=Api 'api/v3/config/host'
  Check 'rollback original update policy' ($hostConfig.branch -eq 'develop' -and !$hostConfig.updateAutomatically -and [string]$hostConfig.updateMechanism -in @('builtIn','0'))
  Stop-Lab
  $report.status='PASS'
} finally {
  try {Stop-Lab; $report.processes_stopped=$true} finally {
    Get-NetFirewallRule -Group $ruleGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
    $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $lab 'upstream-migration-evidence.json') -Encoding utf8
  }
}
