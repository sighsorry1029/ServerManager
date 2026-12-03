param([string]$Configuration = "Debug", [string]$ProjectRoot = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$framework = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
$sdk = @(dotnet --list-sdks)[-1]
if ($sdk -notmatch '^([^ ]+) \[(.+)\]$') { throw 'A .NET SDK is required.' }
$csc = Join-Path (Join-Path $Matches[2] $Matches[1]) 'Roslyn\bincore\csc.dll'
$exe = Join-Path ([IO.Path]::GetTempPath()) ('ServerManager-GraveOwner-' + [Guid]::NewGuid().ToString('N') + '.exe')
try {
    $options = @('/nologo','/noconfig','/nostdlib+','/langversion:10.0','/nullable:enable','/target:exe',"/out:$exe")
    foreach ($name in @('mscorlib.dll','System.dll','System.Core.dll')) { $options += '/reference:' + (Join-Path $framework $name) }
    & dotnet $csc @options (Join-Path $ProjectRoot 'Networking\GraveRecallWorld.cs') (Join-Path $PSScriptRoot 'GraveRecallOwnerSmoke.cs')
    if ($LASTEXITCODE -ne 0) { throw "Grave owner smoke compilation failed ($LASTEXITCODE)." }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw "Grave owner smoke failed ($LASTEXITCODE)." }
}
finally { if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe } }
