[CmdletBinding()]
param(
    [string] $OutputDirectory,
    [switch] $Development,
    [switch] $Recovery
)
$ErrorActionPreference = 'Stop'
if (!$OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot 'out' }
$name = if ($Recovery) { 'VoiceShortcutRecovery.exe' } else { 'VoiceModeMemory.exe' }
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw "Windows .NET Framework 4.x compiler missing at $compiler" }
$release = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'release.json') | ConvertFrom-Json
$artifact = if ($Recovery) { $release.recovery } else { $release }
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('voice-access-build-' + [guid]::NewGuid())
$staged = Join-Path $temporary $name
$versionSource = Join-Path $temporary 'AssemblyVersion.cs'
[void][IO.Directory]::CreateDirectory($temporary)
try {
    if ($Recovery) {
        $sourceDirectory = Join-Path $PSScriptRoot 'src\recovery'
        $sources = 'ShortcutRecovery.cs', 'RejectionMonitor.cs', 'MicrophoneIdentity.cs', 'ShortcutTrace.cs', 'ShortcutTraceLog.cs' |
            ForEach-Object { Join-Path $sourceDirectory $_ }
        $references = @('/r:System.Web.Extensions.dll', '/r:System.Windows.Forms.dll')
    } else {
        $version = [version]$release.version
        [IO.File]::WriteAllLines($versionSource, @(
            'using System.Reflection;'
            "[assembly: AssemblyVersion(`"$version.0`")]"
            "[assembly: AssemblyFileVersion(`"$version.0`")]"
            "[assembly: AssemblyInformationalVersion(`"$version`")]"
        ))
        $sources = @((Join-Path $PSScriptRoot 'src\VoiceModeMemory.cs'), $versionSource)
        $references = @('/r:System.Drawing.dll', '/r:System.Windows.Forms.dll')
    }
    $messages = & $compiler /nologo /target:winexe /optimize+ /platform:x64 @references "/out:$staged" @sources
    if ($LASTEXITCODE -ne 0) { throw "C# compiler failed. $($messages -join [Environment]::NewLine)" }
    if (!$Development) {
        $bytes = [IO.File]::ReadAllBytes($staged)
        # Framework csc assigns the COFF timestamp and a fresh MVID on every invocation.
        $pe = [BitConverter]::ToInt32($bytes, 0x3c)
        if ([BitConverter]::ToUInt32($bytes, $pe) -ne 0x4550) { throw 'Invalid PE signature.' }
        $generatedId = [Reflection.Assembly]::Load($bytes).ManifestModule.ModuleVersionId
        $mvid = $generatedId.ToByteArray()
        $offset = -1
        for ($i = 0; $i -le $bytes.Length - $mvid.Length; $i++) {
            if ($bytes[$i] -ne $mvid[0]) { continue }
            $j = 1
            while ($j -lt $mvid.Length -and $bytes[$i + $j] -eq $mvid[$j]) { $j++ }
            if ($j -eq $mvid.Length) {
                if ($offset -ne -1) { throw 'Ambiguous module ID location.' }
                $offset = $i
            }
        }
        if ($offset -eq -1) { throw 'Module ID not found.' }
        ([guid]$artifact.moduleVersionId).ToByteArray().CopyTo($bytes, $offset)
        # Framework csc also embeds the MVID in the metadata name of its string-switch table.
        $prefix = '<PrivateImplementationDetails>'
        $generatedName = $prefix + $generatedId.ToString('B').ToUpperInvariant() + [char]0
        $nameOffset = [Text.Encoding]::ASCII.GetString($bytes).IndexOf($generatedName, [StringComparison]::Ordinal)
        if ($nameOffset -ge 0) {
            $canonical = ([guid]$artifact.moduleVersionId).ToString('B').ToUpperInvariant()
            [Text.Encoding]::ASCII.GetBytes($canonical).CopyTo($bytes, $nameOffset + $prefix.Length)
        }
        [BitConverter]::GetBytes([uint32]$artifact.peTimestamp).CopyTo($bytes, $pe + 8)
        [IO.File]::WriteAllBytes($staged, $bytes)
        $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $staged).Hash
        if ($actual -ne $artifact.sha256) {
            throw "$name release build hash mismatch. Expected $($artifact.sha256), got $actual. Use -Development for modified source."
        }
    }
    $output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
    $destination = Join-Path $output $name
    [IO.File]::Copy($staged, $destination, $true)
    Get-Item -LiteralPath $destination
} finally {
    [IO.File]::Delete($versionSource)
    if ([IO.File]::Exists($staged)) { [IO.File]::Delete($staged) }
    [IO.Directory]::Delete($temporary)
}
