[CmdletBinding()]
param(
    [switch]$Uninstall,
    [switch]$NoStart,
    [string]$ProfileRoot
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'scripts\voice-commands.ps1')
if ($ProfileRoot) {
    # Alternate profile used by the integration tests.
    $roaming = [IO.Path]::GetFullPath($ProfileRoot)
    $local = Join-Path $roaming 'Local'
    $startup = Join-Path $roaming 'Startup'
} else {
    $roaming = [Environment]::GetFolderPath('ApplicationData')
    $local = [Environment]::GetFolderPath('LocalApplicationData')
    $startup = [Environment]::GetFolderPath('Startup')
}
$folder = Join-Path $roaming 'VoiceAccess\WisprModeMemory'
$configPath = Join-Path $roaming 'VoiceAccess\CustomCommands\en-US\CustomCommands.json'
$exe = Join-Path $folder 'VoiceModeMemory.exe'
$recoveryFolder = Join-Path $local 'Programs\Voice Access Shortcut Recovery'
$recoveryExe = Join-Path $recoveryFolder 'VoiceShortcutRecovery.exe'
$recoveryLogin = Join-Path $startup 'Voice Access Shortcut Recovery.lnk'
$journal = Join-Path $local 'Voice Access Shortcut Recovery\pending-device.txt'
$license = Join-Path $folder 'LICENSE'
$template = Join-Path $folder 'Default action.lnk'
$returnLink = Join-Path $folder 'Return to default.lnk'
$login = Join-Path $startup 'Wispr Voice Access Mode Memory.lnk'
$release = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'release.json') | ConvertFrom-Json
$sourceLicense = Join-Path $PSScriptRoot 'LICENSE'
$shell = New-Object -ComObject WScript.Shell
$created = [Collections.Generic.List[string]]::new()
$started = @{}
$stopped = [Collections.Generic.List[string]]::new()
$removed = [ordered]@{}
$recoveryBackup = $null

function Assert-FileHash([string]$File, [string]$Hash) {
    if ((Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash -ne $Hash) { throw "Unexpected file at $File (SHA-256 mismatch)." }
}
function Test-ExpectedLink([string]$Path, [string]$Target, [string]$Arguments) {
    if ([IO.Directory]::Exists($Path)) { throw "A directory already uses $Path." }
    if (![IO.File]::Exists($Path)) { return $false }
    $link = $shell.CreateShortcut($Path)
    if ($link.TargetPath -ine $Target -or [string]$link.Arguments -cne $Arguments) { throw "Another shortcut already uses $Path." }
    return $true
}
function Add-Link([string]$Path, [string]$Target, [string]$Arguments) {
    if (Test-ExpectedLink $Path $Target $Arguments) { return }
    $temp = Join-Path ([IO.Path]::GetDirectoryName($Path)) ("." + [guid]::NewGuid() + ".lnk")
    try {
        $link = $shell.CreateShortcut($temp)
        $link.TargetPath = $Target
        $link.WorkingDirectory = [IO.Path]::GetDirectoryName($Target)
        $link.Arguments = $Arguments
        $link.Save()
        [void](Test-ExpectedLink $temp $Target $Arguments)
        [IO.File]::Move($temp, $Path)
        $created.Add($Path)
    } finally { [IO.File]::Delete($temp) }
}
function Add-File([string]$Source, [string]$Target, [string]$Hash) {
    if ([IO.File]::Exists($Target)) { Assert-FileHash $Target $Hash; return }
    $temp = "$Target.$([guid]::NewGuid()).tmp"
    try {
        [IO.File]::Copy($Source, $temp)
        Assert-FileHash $temp $Hash
        [IO.File]::Move($temp, $Target)
        $created.Add($Target)
    } finally { [IO.File]::Delete($temp) }
}
function Get-HelperProcess([string]$Target) {
    # Scope process operations to this session and the exact install path.
    $session = (Get-Process -Id $PID).SessionId
    Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($Target)) -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq $session -and $_.Path -ieq $Target }
}
function Start-Helper([string]$Target) {
    if (Get-HelperProcess $Target) { return }
    $process = Start-Process -FilePath $Target -PassThru -WindowStyle Hidden
    if ($process.WaitForExit(1000)) {
        if ($process.ExitCode -eq 0 -and (Get-HelperProcess $Target)) { return }
        throw "$Target exited with code $($process.ExitCode). Check for an existing helper in another installation or a conflicting global hotkey."
    }
    $started.Add($Target, $process)
}
function Stop-Helper([string]$Target) {
    foreach ($process in @(Get-HelperProcess $Target)) {
        if ($process.HasExited) { continue }
        $process.Kill()
        if (!$stopped.Contains($Target)) { $stopped.Add($Target) }
        if (!$process.WaitForExit(5000)) { throw "$Target is still running. Retry setup." }
    }
}
function Restore-InterruptedRecovery {
    # An alternate profile never starts the recovery listener or uses the real microphone.
    if ($ProfileRoot -or ![IO.File]::Exists($journal)) { return }
    $values = [IO.File]::ReadAllLines($journal)
    if ($values.Length -ne 2 -or [string]::IsNullOrEmpty($values[0]) -or
        [string]::Equals($values[0], $values[1], [StringComparison]::Ordinal) -or
        ![string]::Equals($values[0], $values[1], [StringComparison]::OrdinalIgnoreCase)) {
        throw "Invalid recovery journal at $journal."
    }
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\VoiceAccess', $true)
    try {
        if ($key -and [string]::Equals($key.GetValue('VoiceAccessMicrophoneId'), $values[1], [StringComparison]::Ordinal) -and
            $key.GetValueKind('VoiceAccessMicrophoneId') -eq [Microsoft.Win32.RegistryValueKind]::String) {
            $key.SetValue('VoiceAccessMicrophoneId', $values[0], [Microsoft.Win32.RegistryValueKind]::String)
        }
    } finally { if ($key) { $key.Dispose() } }
    [IO.File]::Delete($journal)
}
function Get-SourceExecutable([string]$Name, [switch]$Recovery) {
    $source = Join-Path $PSScriptRoot $Name
    if (![IO.File]::Exists($source)) {
        $source = (& (Join-Path $PSScriptRoot 'build.ps1') -Recovery:$Recovery).FullName
    }
    return $source
}

$lock = [Threading.Mutex]::new($false, 'Local\WisprVoiceAccessModeMemorySetup')
$owned = $false
try {
    try { $owned = $lock.WaitOne(30000) } catch [Threading.AbandonedMutexException] { $owned = $true }
    if (!$owned) { throw 'Another setup is in progress.' }
    $update = Get-CommandUpdate $configPath $folder $Uninstall.IsPresent
    $licenseHash = (Get-FileHash -LiteralPath $sourceLicense).Hash
    if ([IO.File]::Exists($exe)) { Assert-FileHash $exe $release.sha256 }
    $installedRecoveryHash = $null
    if ([IO.File]::Exists($recoveryExe)) {
        $installedRecoveryHash = (Get-FileHash -LiteralPath $recoveryExe -Algorithm SHA256).Hash
        if ($installedRecoveryHash -ne $release.recovery.sha256 -and
            $release.recovery.previousSha256 -notcontains $installedRecoveryHash) {
            throw "Unexpected file at $recoveryExe (SHA-256 mismatch)."
        }
    }
    if ([IO.File]::Exists($license)) { Assert-FileHash $license $licenseHash }
    [void](Test-ExpectedLink $template $exe 'action')
    [void](Test-ExpectedLink $login $exe '')
    [void](Test-ExpectedLink $recoveryLogin $recoveryExe '')

    if ($Uninstall) {
        [void](Test-ExpectedLink $returnLink $exe 'action')
        if (!$ProfileRoot) { Stop-Helper $recoveryExe }
        Restore-InterruptedRecovery
        Stop-Helper $exe
        foreach ($path in @($login, $recoveryLogin, $template, $returnLink, $recoveryExe, $exe, $license)) {
            if (![IO.File]::Exists($path)) { continue }
            $stage = "$path.$([guid]::NewGuid()).uninstall"
            [IO.File]::Move($path, $stage)
            $removed.Add($path, $stage)
        }
        $backup = Save-CommandUpdate $configPath $update
        foreach ($stage in $removed.Values) {
            try { [IO.File]::Delete($stage) } catch { Write-Warning "Could not remove staged file $stage. $($_.Exception.Message)" }
        }
        foreach ($dir in @($folder, $recoveryFolder)) {
            try {
                if ([IO.Directory]::Exists($dir) -and [IO.Directory]::GetFileSystemEntries($dir).Length -eq 0) { [IO.Directory]::Delete($dir) }
            } catch { Write-Warning "Could not remove empty directory $dir. $($_.Exception.Message)" }
        }
    } else {
        $source = Get-SourceExecutable 'VoiceModeMemory.exe'
        $recoverySource = Get-SourceExecutable 'VoiceShortcutRecovery.exe' -Recovery
        Assert-FileHash $source $release.sha256
        Assert-FileHash $recoverySource $release.recovery.sha256
        [void][IO.Directory]::CreateDirectory($folder)
        [void][IO.Directory]::CreateDirectory($recoveryFolder)
        [void][IO.Directory]::CreateDirectory($startup)
        Add-File $source $exe $release.sha256
        Add-File $sourceLicense $license $licenseHash
        Add-Link $template $exe 'action'
        Add-Link $login $exe ''
        Add-Link $recoveryLogin $recoveryExe ''
        if ($installedRecoveryHash -and $installedRecoveryHash -ne $release.recovery.sha256) {
            $staged = "$recoveryExe.$([guid]::NewGuid()).tmp"
            $recoveryBackup = "$recoveryExe.$([guid]::NewGuid()).previous"
            try {
                [IO.File]::Copy($recoverySource, $staged)
                Assert-FileHash $staged $release.recovery.sha256
                Assert-FileHash $recoveryExe $installedRecoveryHash
                if (!$ProfileRoot) { Stop-Helper $recoveryExe }
                Restore-InterruptedRecovery
                [IO.File]::Replace($staged, $recoveryExe, $recoveryBackup)
                Assert-FileHash $recoveryBackup $installedRecoveryHash
            } finally { [IO.File]::Delete($staged) }
        } else {
            Add-File $recoverySource $recoveryExe $release.recovery.sha256
        }
        if (!$NoStart) {
            Start-Helper $exe
            if (!$ProfileRoot) { Start-Helper $recoveryExe }
        }
        $backup = Save-CommandUpdate $configPath $update
        if ($recoveryBackup) {
            try { [IO.File]::Delete($recoveryBackup) } catch { Write-Warning "Could not remove previous executable at $recoveryBackup. $($_.Exception.Message)" }
        }
    }
    [pscustomobject]@{
        Executable = $exe; StartupShortcut = $login; VoiceShortcuts = $configPath; ConfigChanged = $update.Changed; Backup = $backup
        RecoveryExecutable = $recoveryExe; RecoveryStartupShortcut = $recoveryLogin
    }
} catch {
    if ($Uninstall) {
        foreach ($path in $removed.Keys) { [IO.File]::Move($removed[$path], $path) }
        foreach ($target in $stopped) { Start-Helper $target }
    } else {
        foreach ($process in $started.Values) {
            if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        }
        if ($started.ContainsKey($recoveryExe)) { Restore-InterruptedRecovery }
        if ($recoveryBackup -and [IO.File]::Exists($recoveryBackup)) {
            if ([IO.File]::Exists($recoveryExe)) {
                Assert-FileHash $recoveryExe $release.recovery.sha256
                [IO.File]::Replace($recoveryBackup, $recoveryExe, [System.Management.Automation.Language.NullString]::Value)
            } else {
                [IO.File]::Move($recoveryBackup, $recoveryExe)
            }
        }
        foreach ($path in $created) { [IO.File]::Delete($path) }
        foreach ($target in $stopped) { Start-Helper $target }
    }
    throw
} finally {
    if ($owned) { $lock.ReleaseMutex() }
    $lock.Dispose()
}
