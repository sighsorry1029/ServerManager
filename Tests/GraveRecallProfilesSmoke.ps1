param(
    [string]$Configuration = 'Debug',
    [string]$GamePath = 'C:\Program Files (x86)\Steam\steamapps\common\Valheim'
)
$ErrorActionPreference = 'Stop'
# Use the existing isolated headless dependencies and native profile fixtures.
. (Join-Path $PSScriptRoot 'BackupOnlySmoke.ps1') -Configuration $Configuration -GamePath $GamePath -FixtureOnly
$account = 'steamworks:76561198000000001'
$otherAccount = 'steamworks:76561198000000002'
$main = New-Instance 'CharacterIdentity' @($account, '12345')
$alt = New-Instance 'CharacterIdentity' @($account, 'Another Character')
$other = New-Instance 'CharacterIdentity' @($otherAccount, '12345')

function Assert-Ids($Ids, [long[]]$Expected) {
    $actual = @($Ids | Sort-Object)
    Assert-True (($actual -join ',') -ceq (($Expected | Sort-Object) -join ',')) "Owner IDs differ. Expected $Expected, got $actual."
}
function Observe-Owner($Profiles, $Identity, [long]$Id) {
    Invoke-Hidden $Profiles 'Observe' @($Identity, $Id) | Out-Null
}
foreach ($wholeAccount in @($true, $false)) {
    $profiles = New-Instance 'GraveRecallProfiles' @($main, [long]101, $wholeAccount)
    Observe-Owner $profiles $main 0
    Observe-Owner $profiles $alt 202
    Observe-Owner $profiles $other 303
    Observe-Owner $profiles $main 404
    Assert-Throws { Invoke-Hidden $profiles 'GetVerifiedIds' } '*missing*conflicting*'
    Observe-Owner $profiles $main 101
    Observe-Owner $profiles $main 101
    $expected = if ($wholeAccount) { @(101,202,404) } else { @(101) }
    Assert-Ids (Invoke-Hidden $profiles 'GetVerifiedIds') $expected
    Observe-Owner $profiles $other 101
    Assert-Throws { Invoke-Hidden $profiles 'GetVerifiedIds' } '*missing*conflicting*'
}

$parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$leaf = 'sm-grave-profiles-' + [Guid]::NewGuid().ToString('N')
$root = Join-Path $parent $leaf
if (Test-Path -LiteralPath $root) { throw 'Test directory already exists.' }
$service = $null
try {
    $options = New-Instance 'CharacterStorageOptions'
    $layout = New-Instance 'CharacterStorageLayout' @($root)
    $keys = New-Instance 'CharacterStorageKeyProvider' @($layout)
    $codec = New-Instance 'ValheimPlayerProfileCodec' @($options)
    $mode = [Enum]::Parse($plugin.GetType('ServerManager.CharacterSemanticPolicyMode'), 'Observe')
    $policy = New-Instance 'CharacterSemanticPolicy' @($mode, '', [single]800, [single]800, [single]500, [single]100, [single]1000)
    $validator = New-Instance 'CharacterSemanticRevisionValidator' @($codec, (New-Instance 'CharacterSemanticEvaluator' @($policy)))
    $repository = New-Instance 'CharacterRepository' @($layout, $options, $codec, $validator, $null)
    $service = New-Instance 'CharacterSnapshotService' @($options, (New-Instance 'CharacterPeerIdentityResolver'), $keys,
        (New-Instance 'CharacterEnvelopeCodec' @($options)), $codec, $repository, $validator)
    Set-Settings
    $encode = $plugin.GetType('ServerManager.VanillaCharacterFileCodec').GetMethod('Encode', $allStatic)
    function Store-Profile($Identity, [long]$Id) {
        $path = $layout.GetProfilePath($keys.DeriveStorageKey($Identity))
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
        [byte[]]$bytes = New-ProfilePayload $Identity.CharacterName $Id 'grave-test'
        [IO.File]::WriteAllBytes($path, $encode.Invoke($null, [object[]]@($bytes, $options.MaxPayloadBytes)))
    }
    function Read-Ids([bool]$WholeAccount) {
        return ,(Invoke-Hidden $service 'GetGraveOwnerIds' @($main, [long]101, $WholeAccount))
    }
    Store-Profile $alt 202
    Store-Profile $other 303
    Assert-Throws { Read-Ids $true } '*missing*conflicting*'
    # The active character only exists in a session, searchable alongside the disk-only alt.
    $opened = Invoke-Hidden $service 'OpenBackupLocalHostSession' @($main, (New-ProfilePayload $main.CharacterName 101 'live'))
    $session = Get-HostSession $opened
    Assert-Ids (Read-Ids $true) @(101,202)
    Assert-Ids (Read-Ids $false) @(101)
    # A conflicting disk record appearing after admission must fail closed.
    Store-Profile $other 101
    Assert-Throws { Read-Ids $false } '*missing*conflicting*'
    Assert-Throws { Read-Ids $true } '*missing*conflicting*'
    Invoke-Hidden $service 'CloseLocalHostSession' @($session.SessionId) | Out-Null
    Write-Host "PASS grave owner resolution across stored profiles and active sessions ($script:assertions checks)."
} finally {
    if ($null -ne $service) { $service.Dispose() }
    if (Test-Path -LiteralPath $root) {
        $actual = (Get-Item -LiteralPath $root).FullName
        if ([IO.Path]::GetDirectoryName($actual) -ne $parent -or [IO.Path]::GetFileName($actual) -cne $leaf) {
            throw "Refusing to remove unexpected fixture directory $actual"
        }
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}