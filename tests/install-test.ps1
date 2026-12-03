[CmdletBinding()]
param([switch]$ExerciseProcess, [string]$PreviousRecoveryExecutable)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$installer = Join-Path $root 'install.ps1'
$profile = Join-Path ([IO.Path]::GetTempPath()) ("wispr-mode-test-" + [guid]::NewGuid())
$config = Join-Path $profile 'VoiceAccess\CustomCommands\en-US\CustomCommands.json'
$utf8 = [Text.UTF8Encoding]::new($false)
function Assert($Condition, [string]$Message) { if (!$Condition) { throw $Message } }
function Assert-Fails([scriptblock]$Action, [string]$Message, [string]$ExpectedFrame) {
    $failed = $false
    try { $null = & $Action } catch {
        if ($ExpectedFrame -and !$_.ScriptStackTrace.Contains("at $ExpectedFrame,")) { throw }
        $failed = $true
    }
    Assert $failed $Message
}
function Read-Config { Get-Content -LiteralPath $config -Raw | ConvertFrom-Json }
function Run-Setup { & $installer -ProfileRoot $profile -NoStart:(!$ExerciseProcess) }
function Test-RecoveryUpgrade($Installation, $Manifest) {
    $testInstaller = $installer
    if ($PreviousRecoveryExecutable) {
        $prior = (Get-Item -LiteralPath $PreviousRecoveryExecutable).FullName
        $priorHash = (Get-FileHash -LiteralPath $prior).Hash
        Assert ($Manifest.recovery.previousSha256 -contains $priorHash) 'Fixture is not a released prior recovery binary'
    } else {
        # CI needs neither a network download nor a checkout of old release history.
        # In a disposable copy of the package, whitelist the pinned mode binary as the prior fixture.
        $prior = $Installation.Executable
        $priorHash = $Manifest.sha256
        $package = Join-Path $profile 'upgrade-fixture'
        $scripts = [IO.Directory]::CreateDirectory((Join-Path $package 'scripts')).FullName
        Copy-Item -LiteralPath (Join-Path $root 'scripts\voice-commands.ps1') -Destination $scripts
        Copy-Item -LiteralPath $installer, (Join-Path $root 'LICENSE'), $Installation.Executable, $Installation.RecoveryExecutable -Destination $package
        $fixtureManifest = Get-Content -Raw -LiteralPath (Join-Path $root 'release.json') | ConvertFrom-Json
        $fixtureManifest.recovery.previousSha256 = @($Manifest.recovery.previousSha256) + $priorHash
        [IO.File]::WriteAllText((Join-Path $package 'release.json'), ($fixtureManifest | ConvertTo-Json -Depth 5), $utf8)
        $testInstaller = Join-Path $package 'install.ps1'
    }
    Assert ($priorHash -ne $Manifest.recovery.sha256) 'An upgrade needs two distinct helper builds'
    $installed = $Installation.RecoveryExecutable
    $original = [IO.File]::ReadAllText($config)
    $linkHash = (Get-FileHash -LiteralPath $Installation.RecoveryStartupShortcut).Hash
    [IO.File]::Copy($prior, $installed, $true)

    # Force a failure at the config commit, after setup has replaced the old binary.
    $partial = Read-Config
    $partial.CommandList = @($partial.CommandList[0])
    $incomplete = $partial | ConvertTo-Json -Depth 15
    [IO.File]::WriteAllText($config, $incomplete, $utf8)
    $held = [IO.File]::Open($config, 'Open', 'Read', 'Read')
    try {
        Assert-Fails { & $testInstaller -ProfileRoot $profile -NoStart } 'Upgrade ignored the locked config' 'Save-CommandUpdate'
    } finally { $held.Dispose() }
    Assert ((Get-FileHash -LiteralPath $installed).Hash -eq $priorHash) 'Failed upgrade did not restore the prior executable'
    Assert ([IO.File]::ReadAllText($config) -ceq $incomplete) 'Failed upgrade changed the shortcuts'

    [IO.File]::WriteAllText($config, $original, $utf8)
    $upgraded = & $testInstaller -ProfileRoot $profile -NoStart
    Assert ((Get-FileHash -LiteralPath $installed).Hash -eq $Manifest.recovery.sha256) 'Upgrade did not install the new executable'
    Assert (!$upgraded.ConfigChanged -and [IO.File]::ReadAllText($config) -ceq $original) 'Binary upgrade changed the shortcut IDs or actions'
    Assert ((Get-FileHash -LiteralPath $Installation.RecoveryStartupShortcut).Hash -eq $linkHash) 'Binary upgrade changed the Startup link'
    $leftovers = @(Get-ChildItem -LiteralPath ([IO.Path]::GetDirectoryName($installed)) | Where-Object Name -like 'VoiceShortcutRecovery.exe.*')
    Assert ($leftovers.Count -eq 0) 'Upgrade left staging files'

    $otherProfile = Join-Path $profile 'uninstall-previous'
    $other = & $testInstaller -ProfileRoot $otherProfile -NoStart
    [IO.File]::Copy($prior, $other.RecoveryExecutable, $true)
    $null = & $testInstaller -ProfileRoot $otherProfile -Uninstall
    Assert (![IO.File]::Exists($other.RecoveryExecutable) -and ![IO.File]::Exists($other.RecoveryStartupShortcut)) 'Uninstall left the prior release installed'
}
try {
    $result = Run-Setup
    Assert $result.ConfigChanged 'Fresh profile was not configured'
    $commands = (Read-Config).CommandList
    Assert ($commands.Count -eq 2) 'Expected two commands'
    $begin = $commands[0].Details
    $end = $commands[1].Details
    Assert ($begin.Utterance -ceq 'begin dictation' -and $end.Utterance -ceq 'end dictation') 'Wrong phrases'
    Assert (($begin.Actions.intent -join ',') -ceq 'Task.CustomCommand.KeyPress,Task.Command.Mode,Task.CustomCommand.KeyPress') 'Wrong begin order'
    Assert (($end.Actions.intent -join ',') -ceq 'Task.CustomCommand.KeyPress,Task.Command.Mode,Task.CustomCommand.KeyPress,Task.OpenFilePath,Task.Default.Mode') 'Wrong end order'
    Assert ($begin.Actions[0].entities[0].entity -ceq '{{ctrl}}{{alt}}{{shift}}{f9}' -and $end.Actions[2].entities[0].entity -ceq '{{ctrl}}{{alt}}{{shift}}{f10}') 'Wrong memory hotkeys'
    Assert ($begin.Actions[2].entities[0].entity -ceq '{{ctrl}}{{Windows}}{space}' -and $end.Actions[0].entities[0].entity -ceq '{{ctrl}}{{Windows}}{space}') 'Wrong Flow toggle'
    $folder = Split-Path -Parent $result.Executable
    Assert ($end.Actions[3].entities[0].entity -eq (Join-Path $folder 'Return to default.lnk')) 'Wrong profile path'
    $shell = New-Object -ComObject WScript.Shell
    $action = $shell.CreateShortcut((Join-Path $folder 'Default action.lnk'))
    $startup = $shell.CreateShortcut($result.StartupShortcut)
    $recoveryStartup = $shell.CreateShortcut($result.RecoveryStartupShortcut)
    $recoveryFolder = Join-Path $profile 'Local\Programs\Voice Access Shortcut Recovery'
    Assert ($result.RecoveryExecutable -eq (Join-Path $recoveryFolder 'VoiceShortcutRecovery.exe')) 'Recovery was installed outside the test profile'
    Assert ($result.RecoveryStartupShortcut -eq (Join-Path $profile 'Startup\Voice Access Shortcut Recovery.lnk')) 'Wrong recovery Startup location'
    Assert ($action.TargetPath -eq $result.Executable -and $action.Arguments -eq 'action') 'Wrong action shortcut'
    Assert ($startup.TargetPath -eq $result.Executable -and !$startup.Arguments) 'Wrong login shortcut'
    Assert ($recoveryStartup.TargetPath -eq $result.RecoveryExecutable -and !$recoveryStartup.Arguments -and
        $recoveryStartup.WorkingDirectory -eq $recoveryFolder) 'Wrong recovery login shortcut'
    $manifest = Get-Content -Raw (Join-Path $root 'release.json') | ConvertFrom-Json
    Assert ((Get-FileHash $result.Executable).Hash -eq $manifest.sha256) 'Wrong executable'
    Assert ((Get-FileHash $result.RecoveryExecutable).Hash -eq $manifest.recovery.sha256) 'Wrong recovery executable'
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($result.Executable)
    Assert ($info.ProductVersion -ceq $manifest.version -and $info.FileVersion -ceq "$($manifest.version).0") 'Wrong Windows version information'
    Assert ((Get-FileHash (Join-Path $folder 'LICENSE')).Hash -eq (Get-FileHash (Join-Path $root 'LICENSE')).Hash) 'Wrong license'
    $before = [IO.File]::ReadAllText($config)
    # Reproduce v0.1.0, which contained only the mode-memory helper.
    [IO.File]::Delete($result.RecoveryStartupShortcut)
    [IO.File]::Delete($result.RecoveryExecutable)
    $upgrade = Run-Setup
    Assert (!$upgrade.ConfigChanged -and [IO.File]::ReadAllText($config) -ceq $before) 'Upgrade changed shortcut IDs or actions'
    Assert ([IO.File]::Exists($result.RecoveryStartupShortcut) -and [IO.File]::Exists($result.RecoveryExecutable)) 'Upgrade omitted recovery'
    $startupBytes = (Get-FileHash $result.RecoveryStartupShortcut).Hash
    $repeat = Run-Setup
    Assert (!$repeat.ConfigChanged -and [IO.File]::ReadAllText($config) -ceq $before) 'Reinstall changed existing commands'
    Assert ((Get-FileHash $result.RecoveryStartupShortcut).Hash -eq $startupBytes) 'Reinstall replaced the existing recovery link'
    Test-RecoveryUpgrade $result $manifest
    Assert (@(Get-Process VoiceShortcutRecovery -ErrorAction SilentlyContinue | Where-Object Path -eq $result.RecoveryExecutable).Count -eq 0) 'The isolated installer started a live recovery listener'
    if ($ExerciseProcess) {
        Assert (@(Get-Process VoiceModeMemory | Where-Object Path -eq $result.Executable).Count -eq 1) 'Expected one active listener'
    }
    $unrelated = Join-Path $recoveryFolder 'personal.txt'
    [IO.File]::WriteAllText($unrelated,'keep')
    # An in-use recovery binary must roll back login links already staged for removal.
    $held = [IO.File]::Open($result.RecoveryExecutable, 'Open', 'Read', 'Read')
    try {
        Assert-Fails { & $installer -ProfileRoot $profile -Uninstall } 'Uninstall unexpectedly removed a locked recovery executable'
        Assert ([IO.File]::Exists($result.StartupShortcut) -and [IO.File]::Exists($result.RecoveryStartupShortcut) -and
            [IO.File]::ReadAllText($config) -ceq $before) 'Failed uninstall did not restore the original installation'
    } finally { $held.Dispose() }
    $removed = & $installer -ProfileRoot $profile -Uninstall
    Assert ($removed.ConfigChanged -and (Read-Config).CommandList.Count -eq 0) 'Fresh uninstall left commands'
    Assert (!(Test-Path -LiteralPath $result.StartupShortcut) -and !(Test-Path -LiteralPath $result.Executable)) 'Uninstall left installed files'
    Assert (![IO.File]::Exists($result.RecoveryExecutable) -and ![IO.File]::Exists($result.RecoveryStartupShortcut)) 'Uninstall left recovery installed'
    Assert ([IO.File]::ReadAllText($unrelated) -ceq 'keep') 'Uninstall removed a personal file'
    $before = '{"OtherSetting":"preserve","CommandList":[{"CustomIntent":"Example.Custom","Details":{"Utterance":"my shortcut"},"Extra":[1,2]}]}'
    [IO.File]::WriteAllText($config,$before,$utf8)
    $again = Run-Setup
    Assert ([IO.File]::ReadAllText($again.Backup) -ceq $before) 'Backup differs from the original'
    $doc = Read-Config
    Assert ($doc.OtherSetting -ceq 'preserve' -and $doc.CommandList[0].Extra[1] -eq 2) 'Existing data changed'
    $doc.CommandList += [pscustomobject]@{ CustomIntent='Later.Custom'; Details=@{ Utterance='added later' } }
    [IO.File]::WriteAllText($config,($doc | ConvertTo-Json -Depth 15),$utf8)
    $null = & $installer -ProfileRoot $profile -Uninstall
    Assert (((Read-Config).CommandList.CustomIntent -join ',') -ceq 'Example.Custom,Later.Custom') 'Uninstall removed unrelated edits'
    foreach ($invalid in @('{"CommandList":[{"CustomIntent":"Other.Begin","Details":{"Utterance":"begin dictation"}}]}','{"unexpected":true}','invalid JSON')) {
        [IO.File]::WriteAllText($config,$invalid,$utf8)
        Assert-Fails { Run-Setup } 'Invalid voice shortcuts were accepted'
        Assert ([IO.File]::ReadAllText($config) -ceq $invalid) 'Conflict or malformed configuration was overwritten'
        Assert (!(Test-Path -LiteralPath $result.StartupShortcut)) 'Failed setup registered a login item'
    }
    [IO.File]::WriteAllText($config,'{"CommandList":[]}', $utf8)
    [IO.File]::WriteAllText($result.RecoveryExecutable,'unrelated')
    Assert-Fails { Run-Setup } 'Setup replaced an unrelated recovery executable'
    Assert-Fails { & $installer -ProfileRoot $profile -Uninstall } 'Uninstall accepted an unrelated recovery executable'
    Assert ([IO.File]::ReadAllText($result.RecoveryExecutable) -ceq 'unrelated') 'Unexpected binary changed'
    [IO.File]::Delete($result.RecoveryExecutable)
    $conflict = $shell.CreateShortcut($result.RecoveryStartupShortcut)
    $conflict.TargetPath = $unrelated
    $conflict.Save()
    Assert-Fails { Run-Setup } 'Setup replaced an unrelated Startup link'
    Assert ($shell.CreateShortcut($result.RecoveryStartupShortcut).TargetPath -eq $unrelated) 'Unexpected Startup link changed'
    [IO.File]::Delete($result.RecoveryStartupShortcut)
    [IO.File]::Delete($config)
    [void][IO.Directory]::CreateDirectory($config)
    Assert-Fails { Run-Setup } 'Config destination conflict was ignored'
    foreach ($path in @($result.Executable, $result.StartupShortcut, $result.RecoveryExecutable, $result.RecoveryStartupShortcut)) {
        Assert (![IO.File]::Exists($path)) "Failed installation left $path"
    }
    'Passed install, previous recovery upgrade and rollback, upgrade from v0.1.0, reinstall, profile isolation, backup, merge, conflicts and uninstall.'
} finally {
    if ($ExerciseProcess -and $result) {
        Get-Process -Name VoiceModeMemory -ErrorAction SilentlyContinue | Where-Object Path -eq $result.Executable | Stop-Process
    }
    # This disposable profile is created with a fresh GUID directly under the system temp directory.
    $full = [IO.Path]::GetFullPath($profile)
    $parent = [IO.Path]::GetDirectoryName($full)
    if ($parent -eq [IO.Path]::GetTempPath().TrimEnd('\') -and [IO.Path]::GetFileName($full) -match '^wispr-mode-test-[0-9a-f-]{36}$' -and [IO.Directory]::Exists($full)) {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
