$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$lab=Join-Path $env:RUNNER_TEMP 'snx-rc1-windows-pilot'
$data=Join-Path $lab 'policy-data'
$root=Join-Path $lab 'managed'
$bin=Join-Path $root 'bin'
$source=Join-Path $lab 'current/win-x64/net10.0/Sonarr'
$group='SNX-Policy-'+[guid]::NewGuid().ToString()
$proc=$null
$report=[ordered]@{candidate='1d696e753f1fc80dd92ee3a17877d111935120e7'; checks=[ordered]@{}; status='FAIL'; processes_stopped=$false}
function Check([string]$name,[bool]$ok) {
  $report.checks[$name]=$(if($ok){'PASS'}else{'FAIL'})
  Write-Host "$name : $($report.checks[$name])"
  if(!$ok){throw "Check failed: $name"}
}
function Stop-Lab {
  if($null -ne $script:proc){
    $script:proc.Refresh()
    if(!$script:proc.HasExited){Stop-Process -Id $script:proc.Id -Force;$script:proc.WaitForExit(15000)|Out-Null}
    if(!$script:proc.HasExited){throw 'Pilot process did not stop'}
    $script:proc.Dispose()
    $script:proc=$null
  }
}
function Api([string]$path){
  Invoke-RestMethod -Uri "http://127.0.0.1:$port/$path" -Headers @{'X-Api-Key'=$key} -TimeoutSec 10
}
try {
  New-Item -ItemType Directory -Path $root,$data | Out-Null
  Copy-Item -LiteralPath $source -Destination $bin -Recurse
  $package=@'
PackageVersion=5.0.0.9-snx-rc1
PackageAuthor=NeoniX
UpdateMethod=External
UpdateMethodMessage=Managed by SNX; use the verified fork package.
Branch=snx-v5
'@
  [IO.File]::WriteAllText((Join-Path $root 'package_info'),$package,[Text.UTF8Encoding]::new($false))
  $sourceFiles=@(Get-ChildItem -LiteralPath $source -File -Recurse -Force)
  $ok=$true
  foreach($file in $sourceFiles){
    $rel=[IO.Path]::GetRelativePath($source,$file.FullName)
    $target=Join-Path $bin $rel
    if(!(Test-Path -LiteralPath $target -PathType Leaf) -or (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -cne (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash){$ok=$false;break}
  }
  Check 'all binary and UI bytes unchanged' ($ok -and $sourceFiles.Count -eq 898 -and @(Get-ChildItem -LiteralPath $bin -File -Recurse -Force).Count -eq 898)
  foreach($exe in @(Get-ChildItem -LiteralPath $bin -Filter '*.exe' -File -Recurse)){
    New-NetFirewallRule -DisplayName ('SNX policy '+$exe.Name) -Group $group -Direction Outbound -Action Block -Program $exe.FullName -RemoteAddress Any -Profile Any | Out-Null
  }
  Check 'outbound firewall rules installed' (@(Get-NetFirewallRule -Group $group).Count -gt 0)
  $listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
  $listener.Start();$port=$listener.LocalEndpoint.Port;$listener.Stop()
  $key=[guid]::NewGuid().ToString('N')
  $config="<Config><BindAddress>127.0.0.1</BindAddress><Port>$port</Port><EnableSsl>False</EnableSsl><LaunchBrowser>False</LaunchBrowser><AuthenticationMethod>Forms</AuthenticationMethod><AuthenticationRequired>DisabledForLocalhost</AuthenticationRequired><ApiKey>$key</ApiKey><AnalyticsEnabled>False</AnalyticsEnabled><UpdateAutomatically>False</UpdateAutomatically><UpdateMechanism>BuiltIn</UpdateMechanism><Branch>develop</Branch></Config>"
  [IO.File]::WriteAllText((Join-Path $data 'config.xml'),$config,[Text.UTF8Encoding]::new($false))
  $script:proc=Start-Process -FilePath (Join-Path $bin 'Sonarr.Console.exe') -WorkingDirectory $bin -ArgumentList @('/nobrowser',('/data="'+$data+'"')) -PassThru -UseNewEnvironment -RedirectStandardOutput (Join-Path $lab 'policy.stdout.log') -RedirectStandardError (Join-Path $lab 'policy.stderr.log')
  $status=$null;$hostConfig=$null
  for($n=0;$n -lt 90;$n++){
    $script:proc.Refresh()
    if($script:proc.HasExited){throw 'Managed pilot exited'}
    try{
      $status=Api 'api/v3/system/status'
      $hostConfig=Api 'api/v3/config/host'
      if(([string]$hostConfig.updateMechanism -eq 'external' -or [string]$hostConfig.updateMechanism -eq '10') -and $hostConfig.branch -eq 'snx-v5'){break}
    }catch{}
    Start-Sleep -Seconds 2
  }
  Check 'actual runtime 5.0.0.9' ($null -ne $status -and $status.version -eq '5.0.0.9')
  Check 'isolated data path' ([IO.Path]::GetFullPath($status.appData) -eq [IO.Path]::GetFullPath($data))
  Check 'native package author' ($status.packageAuthor -eq 'NeoniX')
  Check 'native package version' ($status.packageVersion -eq '5.0.0.9-snx-rc1')
  Check 'native package method external' ([string]$status.packageUpdateMechanism -in @('external','10'))
  Check 'existing BuiltIn config normalized to External' ([string]$hostConfig.updateMechanism -in @('external','10'))
  Check 'existing develop branch normalized to snx-v5' ($hostConfig.branch -eq 'snx-v5')
  Check 'automatic update disabled' (!$hostConfig.updateAutomatically)
  foreach($path in @('indexer','downloadclient','rootfolder','series')){
    $result=Api "api/v3/$path"
    Check "empty $path" ($null -eq $result -or @($result).Count -eq 0)
  }
  Check 'queue empty' ((Api 'api/v3/queue?page=1&pageSize=10').totalRecords -eq 0)
  Stop-Lab
  [xml]$saved=Get-Content -LiteralPath (Join-Path $data 'config.xml') -Raw
  Check 'package policy persisted to config' ($saved.Config.Branch -eq 'snx-v5' -and [string]$saved.Config.UpdateMechanism -in @('External','10') -and $saved.Config.UpdateAutomatically -eq 'False')
  $report.status='PASS'
}finally{
  try{Stop-Lab;$report.processes_stopped=$true}finally{
    Get-NetFirewallRule -Group $group -ErrorAction SilentlyContinue|Remove-NetFirewallRule -ErrorAction SilentlyContinue
    $report|ConvertTo-Json -Depth 8|Set-Content -LiteralPath (Join-Path $lab 'package-policy-evidence.json') -Encoding utf8
  }
}
