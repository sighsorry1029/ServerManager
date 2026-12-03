param([string]$Configuration='Debug', [string]$ProjectRoot=(Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference='Stop'
$framework=Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
$sdk=@(& dotnet --list-sdks)[-1]
if ($sdk -notmatch '^([^ ]+) \[(.+)\]$') { throw 'A modern .NET SDK is required.' }
$csc=Join-Path (Join-Path $Matches[2] $Matches[1]) 'Roslyn\bincore\csc.dll'
$base=Join-Path ([IO.Path]::GetTempPath()) ('ServerManager-GraveTarget-'+[Guid]::NewGuid().ToString('N'))
$exe=$base+'.exe'; $stdout=$base+'.out'; $stderr=$base+'.err'; $proc=$null
try {
    $compile=@('/nologo','/noconfig','/nostdlib+','/langversion:10.0','/nullable:enable','/target:exe',"/out:$exe")
    foreach ($dll in @('mscorlib.dll','System.dll','System.Core.dll')) { $compile+='/reference:'+(Join-Path $framework $dll) }
    & dotnet $csc @compile (Join-Path $ProjectRoot 'Networking\ServerManagerRuntime.GraveRecall.cs') (Join-Path $ProjectRoot 'Character\GraveRecallProfiles.cs') (Join-Path $PSScriptRoot 'GraveRecallTargetSmoke.cs')
    if ($LASTEXITCODE -ne 0) { throw "Grave target test compilation failed ($LASTEXITCODE)." }
    $proc=Start-Process -FilePath $exe -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    $null=$proc.Handle
    if (!$proc.WaitForExit(10000)) { throw 'Grave target test timed out after 10s.' }
    Get-Content -LiteralPath $stdout; Get-Content -LiteralPath $stderr
    if ($proc.ExitCode -ne 0) { throw "Grave target test failed ($($proc.ExitCode))." }
} finally {
    if ($null -ne $proc) {
        if (!$proc.HasExited) {$proc.Kill(); [void]$proc.WaitForExit(5000)}
        $proc.Dispose()
    }
    foreach ($file in @($exe,$stdout,$stderr)) {if (Test-Path -LiteralPath $file) {Remove-Item -LiteralPath $file -Force}}
}
