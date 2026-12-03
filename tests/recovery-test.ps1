[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$src = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\recovery'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$fixture = 'WisprRecoveryTest' + [guid]::NewGuid().ToString('N')
$build = [IO.Directory]::CreateDirectory((Join-Path $tempRoot $fixture))

function Build-And-Run([string]$Name, [string[]]$Sources) {
    $exe = Join-Path $build.FullName ($Name + '.exe')
    & $compiler /nologo /optimize+ /target:exe "/out:$exe" @Sources
    if ($LASTEXITCODE -ne 0) { throw "Failed to compile $Name" }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw "$Name returned $LASTEXITCODE" }
}

function Set-FixtureIdentity([string]$Code, [string]$Production, [string]$Substitute) {
    if ([regex]::Matches($Code, [regex]::Escape($Production)).Count -ne 1) {
        throw "Expected one '$Production' in RejectionMonitor.cs. Review fixture isolation before running."
    }
    return $Code.Replace($Production, $Substitute)
}

try {
    $monitor = Join-Path $src 'RejectionMonitor.cs'
    $trace = Join-Path $src 'ShortcutTrace.cs'
    $traceLog = Join-Path $src 'ShortcutTraceLog.cs'
    Build-And-Run 'ShortcutTraceTests' @($trace, (Join-Path $PSScriptRoot 'recovery\ShortcutTraceTests.cs'))
    Build-And-Run 'ShortcutTraceLogTests' @($traceLog, (Join-Path $PSScriptRoot 'recovery\ShortcutTraceLogTests.cs'))
    Build-And-Run 'MatcherTests' @(
        $monitor
        $trace
        (Join-Path $src 'MicrophoneIdentity.cs')
        (Join-Path $PSScriptRoot 'recovery\MatcherTests.cs')
    )

    # The protocol uses native window/process discovery and the actual Windows
    # kernel objects. Redirect only their identity literals in the disposable build.
    $code = [IO.File]::ReadAllText($monitor)
    foreach ($name in 'DBWIN_BUFFER','DBWIN_BUFFER_READY','DBWIN_DATA_READY') {
        $code = Set-FixtureIdentity $code ('"' + $name + '"') ('"' + $fixture + '-' + $name + '"')
    }
    $code = Set-FixtureIdentity $code 'FindWindow("Voice access", "Voice access")' ('FindWindow("Static", "' + $fixture + '")')
    $code = Set-FixtureIdentity $code '"VoiceAccess"' ('"' + $fixture + '"')
    $isolated = Join-Path $build.FullName 'IsolatedRejectionMonitor.cs'
    [IO.File]::WriteAllText($isolated, $code)
    Build-And-Run $fixture @($isolated, $trace, $traceLog, (Join-Path $PSScriptRoot 'recovery\DebugChannelTests.cs'))
}
finally {
    if ($build.Parent.FullName -ine $tempRoot -or $build.Name -cne $fixture) {
        throw "Unexpected test directory $($build.FullName)"
    }
    Remove-Item -LiteralPath $build.FullName -Recurse -Force
}
