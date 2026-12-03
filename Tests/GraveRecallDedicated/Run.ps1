param(
    [Parameter(Mandatory)][string] $FixtureSource,
    [Parameter(Mandatory)][string] $ModDll,
    [Parameter(Mandatory)][string] $Output,
    [string] $BepInExPackPath,
    [switch] $PreflightOnly,
    [switch] $BootstrapChunked
)
$ErrorActionPreference='Stop'
$src=[IO.Path]::GetFullPath($FixtureSource)
$loader=if($BepInExPackPath){[IO.Path]::GetFullPath($BepInExPackPath)}else{$src}
$out=[IO.Path]::GetFullPath($Output)
$mod=[IO.Path]::GetFullPath($ModDll)
if(Test-Path -LiteralPath $out) { throw "Choose a new output directory for this disposable run: $out" }
foreach($f in @("$src/valheim_server.exe","$loader/BepInEx/core/BepInEx.dll","$loader/winhttp.dll","$loader/doorstop_config.ini",$mod)) {
    if(!(Test-Path -LiteralPath $f -PathType Leaf)) { throw "Missing input $f" }
}
$hostPath=Join-Path $out 'host'
$save=Join-Path $out 'save'
New-Item -ItemType Directory -Path $hostPath,$save,"$hostPath/BepInEx/plugins","$hostPath/BepInEx/config","$hostPath/BepInEx/patchers" -Force | Out-Null
dotnet build "$PSScriptRoot/Probe.csproj" -c Debug "-p:Managed=$src/valheim_server_Data/Managed" "-p:BepCore=$loader/BepInEx/core" -v:q
if($LASTEXITCODE) { throw 'Probe build failed' }
foreach($n in @('MonoBleedingEdge','doorstop_libs','valheim_server_Data','D3D12','BepInEx/core')) {
    $from=if($n -in 'doorstop_libs','BepInEx/core'){$loader}else{$src}
    if(!(Test-Path -LiteralPath "$from/$n")){continue}
    robocopy "$from/$n" "$hostPath/$n" /E /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if($LASTEXITCODE -gt 7) {throw "Cannot copy $n"}
}
Get-ChildItem -File -LiteralPath $src | Where-Object {$_.Name -ne 'winhttp.dll' -and ($_.Extension -in '.dll','.exe' -or $_.Name -eq 'steam_appid.txt')} | Copy-Item -Destination $hostPath
foreach($bootstrap in 'winhttp.dll','doorstop_config.ini','.doorstop_version'){
    if(Test-Path -LiteralPath "$loader/$bootstrap"){Copy-Item -LiteralPath "$loader/$bootstrap" -Destination "$hostPath/$bootstrap" -Force}
}
if($BepInExPackPath -and (Test-Path -LiteralPath "$loader/BepInEx/config/BepInEx.cfg")){
    Copy-Item -LiteralPath "$loader/BepInEx/config/BepInEx.cfg" -Destination "$hostPath/BepInEx/config/BepInEx.cfg"
}
# Change equal-length company/product names in the disposable copy to isolate Unity preferences.
$enc=[Text.Encoding]::GetEncoding(28591)
$product='GR'+[guid]::NewGuid().ToString('N').Substring(0,5)
foreach($name in 'app.info','globalgamemanagers'){
    $f="$hostPath/valheim_server_Data/$name"
    $t=$enc.GetString([IO.File]::ReadAllBytes($f))
    if([regex]::Matches($t,'IronGate').Count -ne 1 -or [regex]::Matches($t,'Valheim').Count -ne 1){throw "Unexpected Unity identity in $f"}
    [IO.File]::WriteAllBytes($f,$enc.GetBytes($t.Replace('IronGate','GravTest').Replace('Valheim',$product)))
}
$probe="$PSScriptRoot/bin/Debug/netstandard2.1/GraveRecallDedicatedProbe.dll"
Copy-Item -LiteralPath $mod -Destination "$hostPath/BepInEx/plugins/ServerManager.dll"
Copy-Item -LiteralPath $probe -Destination "$hostPath/BepInEx/plugins/"
Get-FileHash "$hostPath/BepInEx/plugins/*.dll","$hostPath/valheim_server_Data/Managed/assembly_valheim.dll","$hostPath/BepInEx/core/BepInEx.dll","$hostPath/BepInEx/core/BepInEx.Preloader.dll","$hostPath/winhttp.dll","$hostPath/doorstop_config.ini" | ForEach-Object {"$($_.Hash)  $([IO.Path]::GetFileName($_.Path))"} | Set-Content "$out/hashes.txt"
$used=[Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveUdpListeners().Port
do {$port=Get-Random -Minimum 38000 -Maximum 49000} while($port -in $used -or ($port+1) -in $used)
$phases=if($PreflightOnly){@('preflight')}elseif($BootstrapChunked){@('bootstrap','move','reload')}else{@('move','reload')}
$previousEnvironment=@{}
foreach($k in 'SteamAppId','SM_GRAVE_FIXTURE','SM_GRAVE_PHASE'){
    $previousEnvironment[$k]=[Environment]::GetEnvironmentVariable($k,[EnvironmentVariableTarget]::Process)
}
$env:SM_GRAVE_FIXTURE=$out
$env:SteamAppId='892970'
try {
    foreach($phase in $phases){
        $env:SM_GRAVE_PHASE=$phase
        $log=Join-Path $out "$phase-game.log"
        $argLine='-batchmode -nographics -public 0 -name PrivateGraveFixture -world PrivateGraveFixture -port '+$port+' -password '+[guid]::NewGuid().ToString('N')+' -savedir "'+$save+'" -logFile "'+$log+'"'
        $p=Start-Process -FilePath "$hostPath/valheim_server.exe" -WorkingDirectory $hostPath -ArgumentList $argLine -WindowStyle Hidden -PassThru
        try {
            if(!$p.WaitForExit(260000)){throw "Private server timed out in $phase"}
            Copy-Item -LiteralPath "$hostPath/BepInEx/LogOutput.log" -Destination "$out/$phase-bepinex.log"
            if($p.ExitCode -ne 0 -or !(Test-Path -LiteralPath "$out/PASS-$phase")){throw "Private $phase failed; inspect $out"}
            Get-Content "$out/probe-$phase.log"
        } finally {
            if(!$p.HasExited){$p.Kill(); $p.WaitForExit()}
            $p.Dispose()
        }
    }
    if(Test-Path -LiteralPath "$out/terminal-mismatch.txt"){throw (Get-Content "$out/terminal-mismatch.txt" -Raw)}
} finally {
    foreach($k in $previousEnvironment.Keys){
        [Environment]::SetEnvironmentVariable($k,$previousEnvironment[$k],[EnvironmentVariableTarget]::Process)
    }
}
