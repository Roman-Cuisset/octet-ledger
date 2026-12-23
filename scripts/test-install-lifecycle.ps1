<#
.SYNOPSIS
Runs the complete isolated native Windows installation/recovery/release gate.
.DESCRIPTION
Requires PowerShell 7 and .NET 10 SDK (to compile a real incompatible rollback fixture).
Never targets the user's installed collector. -EvidencePath explicitly retains only
fixture version/boot/session/timestamps and step results; temporary installations,
fixture processes, installation-scoped tasks/startup registry and PATH changes are cleaned.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PackagePath,

    [string]$EvidencePath,

    [string]$RollbackFixtureExecutable
)

$ErrorActionPreference = 'Stop'
$evidence = [ordered]@{
    scenario = 'install-update-stop-crash-stall-rollback-uninstall'
    status = 'running'
    startedUtc = [DateTimeOffset]::UtcNow.ToString('O')
    architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    bootUtc = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString('O')
    sessionId = [System.Diagnostics.Process]::GetCurrentProcess().SessionId
    steps = [System.Collections.Generic.List[object]]::new()
}
function Record-Step([string]$Name) {
    $evidence.steps.Add(@{ name = $Name; status = 'pass'; completedUtc = [DateTimeOffset]::UtcNow.ToString('O') })
}
function Get-Sha256Hex([string]$Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([System.BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '') }
    finally { $sha.Dispose(); $stream.Dispose() }
}
function Copy-ItemWithRetry([string]$Source, [string]$Destination) {
    for ($attempt = 1; $attempt -le 20; $attempt++) {
        try {
            Copy-Item -LiteralPath $Source -Destination $Destination -Force -ErrorAction Stop
            return
        }
        catch {
            if ($attempt -eq 20) { throw }
            Start-Sleep -Milliseconds 250
        }
    }
}
function Assert-InstalledZoneMarker {
    if (Get-Item -LiteralPath $installedExecutable -Stream Zone.Identifier -ErrorAction SilentlyContinue) {
        throw 'The installed executable retained the repeated Internet-origin execution warning.'
    }
    if (-not (Get-Item -LiteralPath $downloadExecutable -Stream Zone.Identifier -ErrorAction SilentlyContinue)) {
        throw 'The original download was unblocked instead of only the installed copy.'
    }
    if ((Get-Content -LiteralPath $installedExecutable -Stream lifecycle-metadata -Raw).Trim() -ne 'retained metadata') {
        throw 'Removing the installed Internet mark discarded an unrelated named stream.'
    }
}
function Assert-PreservedInstallation([string]$ExpectedHash) {
    if ((Get-Sha256Hex $installedExecutable) -ne $ExpectedHash) { throw 'An installation failure changed the working executable.' }
    if ((Get-Sha256Hex $settingsPath) -ne $settingsHash) { throw 'Installation or rollback changed existing settings.' }
    & $candidateExecutable database verify (Join-Path $testDataDirectory 'octetledger.db')
    if ($LASTEXITCODE -ne 0) { throw 'Installation or rollback lost existing application statistics.' }
    Assert-InstalledZoneMarker
}
function Assert-NoCollectorRegistration([string]$Operation) {
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'SilentlyContinue'
    try {
        & schtasks.exe /Query /TN $watchdogTaskName 2>$null | Out-Null
        $taskExitCode = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $previousPreference }
    if ($taskExitCode -eq 0) { throw "$Operation retained the independent watchdog task." }
    $startup = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue
    if ($null -ne $startup -and $null -ne $startup.PSObject.Properties[$startupValueName]) {
        throw "$Operation retained the startup registry value."
    }
}
function Test-CandidateFailure([string]$Operation, [string]$Mode, [scriptblock]$Action, [string]$ExpectedHash) {
    $pidFile = Join-Path $testRoot 'candidate.pid'
    $launcher = Join-Path $testDataDirectory 'collector-launcher.exe'
    $launcherHash = Get-Sha256Hex $launcher
    Remove-Item -LiteralPath $pidFile -ErrorAction SilentlyContinue
    $env:OCTETLEDGER_VALIDATION_MODE = $Mode
    $env:OCTETLEDGER_VALIDATION_PID_FILE = $pidFile
    $isTimeout = $Mode.StartsWith('hang-', [StringComparison]::Ordinal)
    $expectedError = if ($isTimeout) { 'did not complete within' } else { 'failed with exit code 42. Validation fixture rejected collector installation.' }
    $failureMessage = $null
    try {
        try { & $Action }
        catch { $failureMessage = $_.Exception.Message }
    }
    finally {
        Remove-Item Env:OCTETLEDGER_VALIDATION_MODE -ErrorAction SilentlyContinue
        Remove-Item Env:OCTETLEDGER_VALIDATION_PID_FILE -ErrorAction SilentlyContinue
    }
    if (-not $failureMessage -or -not $failureMessage.Contains($expectedError)) {
        throw "$Operation did not report the expected $Mode failure. Actual error: $failureMessage"
    }
    if ($isTimeout) {
        if (-not (Test-Path -LiteralPath $pidFile)) { throw 'The timeout fixture did not reach its hanging command.' }
        $candidatePid = [int](Get-Content -LiteralPath $pidFile -Raw)
        if (Get-Process -Id $candidatePid -ErrorAction SilentlyContinue) { throw 'The timed-out executable is still running.' }
    }
    Assert-PreservedInstallation $ExpectedHash
    if ((Get-Sha256Hex $launcher) -ne $launcherHash) { throw "$Operation failed to restore the working launcher." }
    Record-Step "$Operation-candidate-$Mode-rejected-and-existing-data-preserved"
}
$resolvedPackage = (Resolve-Path -LiteralPath $PackagePath).Path
$testRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("octetledger lifecycle " + [Guid]::NewGuid().ToString('N'))
$packageDirectory = Join-Path $testRoot 'package'
$testLocalAppData = Join-Path $testRoot 'localappdata'
$originalLocalAppData = $env:LOCALAPPDATA
$originalUserPath = [Environment]::GetEnvironmentVariable('Path', 'User')
$originalFailureInjection = $env:OCTETLEDGER_TEST_FAIL_AFTER_REPLACEMENT
$originalValidationMode = $env:OCTETLEDGER_VALIDATION_MODE
$originalValidationPid = $env:OCTETLEDGER_VALIDATION_PID_FILE
Remove-Item Env:OCTETLEDGER_VALIDATION_MODE -ErrorAction SilentlyContinue
Remove-Item Env:OCTETLEDGER_VALIDATION_PID_FILE -ErrorAction SilentlyContinue
Remove-Item Env:OCTETLEDGER_TEST_FAIL_AFTER_REPLACEMENT -ErrorAction SilentlyContinue

try {
    New-Item -ItemType Directory -Path $packageDirectory -Force | Out-Null
    New-Item -ItemType Directory -Path $testLocalAppData -Force | Out-Null
    Expand-Archive -LiteralPath $resolvedPackage -DestinationPath $packageDirectory
    . (Join-Path $packageDirectory 'process.ps1')
    $restoreSource = Join-Path $testRoot 'restore-source.fixture'
    $restoreDestination = Join-Path $testRoot 'restore-destination.fixture'
    $restoreBackup = Join-Path $testRoot 'restore-backup.fixture'
    $lockReady = Join-Path $testRoot 'restore-locked.fixture'
    $lockChecked = Join-Path $testRoot 'restore-lock-checked.fixture'
    Set-Content -LiteralPath $restoreSource -Value 'working binary'
    Set-Content -LiteralPath $restoreDestination -Value 'rejected binary'
    $holder = Start-ThreadJob -ArgumentList $restoreDestination, $lockReady, $lockChecked -ScriptBlock {
        param($Destination, $ReadyPath, $CheckedPath)
        $handle = [IO.File]::Open($Destination, 'Open', 'ReadWrite', 'None')
        try {
            Set-Content -LiteralPath $ReadyPath -Value 'locked'
            for ($attempt = 0; $attempt -lt 100 -and -not (Test-Path -LiteralPath $CheckedPath); $attempt++) {
                Start-Sleep -Milliseconds 50
            }
            Start-Sleep -Milliseconds 500
        }
        finally { $handle.Dispose() }
    }
    try {
        for ($attempt = 0; $attempt -lt 100 -and -not (Test-Path -LiteralPath $lockReady); $attempt++) {
            Start-Sleep -Milliseconds 50
        }
        if (-not (Test-Path -LiteralPath $lockReady)) { throw 'The rollback sharing violation fixture did not start.' }
        $initialReplaceBlocked = $false
        try { [IO.File]::Replace($restoreSource, $restoreDestination, $restoreBackup, $true) }
        catch [IO.IOException] { $initialReplaceBlocked = $true }
        if (-not $initialReplaceBlocked) { throw 'The rollback fixture did not reproduce a sharing violation.' }
        Set-Content -LiteralPath $lockChecked -Value 'sharing violation confirmed'
        Replace-OctetLedgerExecutable $restoreSource $restoreDestination $restoreBackup
        if ((Get-Content -LiteralPath $restoreDestination -Raw).Trim() -ne 'working binary' -or
            (Get-Content -LiteralPath $restoreBackup -Raw).Trim() -ne 'rejected binary') { throw 'Retry did not restore the working binary and preserve its backup.' }
        Record-Step 'atomic-rollback-recovery-retries-a-file-sharing-violation'
    }
    finally {
        if (-not (Wait-Job -Job $holder -Timeout 5)) { Stop-Job -Job $holder }
        Receive-Job -Job $holder -Wait -AutoRemoveJob
    }
    $downloadExecutable = Join-Path $packageDirectory 'octetledger.exe'
    Set-Content -LiteralPath $downloadExecutable -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3"
    Set-Content -LiteralPath $downloadExecutable -Stream lifecycle-metadata -Value 'retained metadata'
    $env:LOCALAPPDATA = $testLocalAppData
    $installScript = Join-Path $packageDirectory 'install.ps1'
    $uninstallScript = Join-Path $packageDirectory 'uninstall.ps1'
    $installedExecutable = Join-Path $testLocalAppData 'Programs\OctetLedger\octetledger.exe'
    $testDataDirectory = Join-Path $testLocalAppData 'OctetLedger'
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $identityBytes = [System.Text.Encoding]::UTF8.GetBytes([System.IO.Path]::GetFullPath($testDataDirectory).ToUpperInvariant())
        $installationId = ([System.BitConverter]::ToString($sha.ComputeHash($identityBytes))).Replace('-', '').Substring(0, 16)
    }
    finally { $sha.Dispose() }
    $watchdogTaskName = "OctetLedger Watchdog $installationId"
    $startupValueName = "OctetLedger Collector $installationId"

    & $installScript
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $installedExecutable)) {
        throw 'Fresh installation failed.'
    }
    Assert-InstalledZoneMarker
    Record-Step 'download-mark-retained-installed-mark-cleared-other-streams-preserved'
    $evidence.version = (& $installedExecutable version) -join ' '
    if ($LASTEXITCODE -ne 0) { throw 'Installed version could not be read.' }
    & $installedExecutable database check
    if ($LASTEXITCODE -ne 0) { throw 'Database integrity check failed after installation.' }

    $readyPath = Join-Path $testDataDirectory 'collector.ready'
    for ($attempt = 0; $attempt -lt 60 -and -not (Test-Path -LiteralPath $readyPath); $attempt++) {
        Start-Sleep -Milliseconds 500
    }
    if (-not (Test-Path -LiteralPath $readyPath)) { throw 'The initial collector did not record a successful collection.' }
    Record-Step 'fresh-install-and-first-successful-collection'
    $task = Get-ScheduledTask -TaskName $watchdogTaskName
    $action = $task.Actions[0]
    if ($action.Execute -ne (Join-Path $testDataDirectory 'collector-launcher.exe') -or
        $action.Arguments -notlike "*$installedExecutable*" -or
        $task.Principal.LogonType -ne 'Interactive' -or $task.Principal.RunLevel -ne 'Limited' -or
        !($task.Triggers | Where-Object { $_.CimClass.CimClassName -eq 'MSFT_TaskLogonTrigger' })) {
        throw "Unexpected task registration: $($action.Execute) $($action.Arguments); $($task.Principal.LogonType)/$($task.Principal.RunLevel)."
    }
    $startup = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue
    if ($startup.PSObject.Properties[$startupValueName] -or @(Get-ChildItem $testDataDirectory -Filter '*.vbs').Count) {
        throw 'The new installation created legacy startup resources.'
    }
    Record-Step 'native-per-user-logon-and-watchdog-registration'
    $readyBeforeStop = Get-Content -LiteralPath $readyPath -Raw
    & $installedExecutable collector stop
    $stopped = & $installedExecutable collector status 2>&1
    if (($stopped -join "`n") -notmatch 'Installed, stopped') { throw 'Collector did not report a stopped state.' }
    & $installedExecutable collector ensure
    if ($LASTEXITCODE -ne 0) { throw 'A deliberately stopped collector failed its watchdog check.' }
    & schtasks.exe /Run /TN $watchdogTaskName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'The independent watchdog task could not be run.' }
    Start-Sleep -Seconds 2
    $stopped = & $installedExecutable collector status 2>&1
    if (($stopped -join "`n") -notmatch 'Installed, stopped') {
        throw 'The watchdog restarted a deliberately stopped collector.'
    }
    if (Test-Path -LiteralPath (Join-Path $testDataDirectory 'collector.pid')) {
        throw 'A deliberately stopped collector retained a worker PID.'
    }
    if (-not (Test-Path -LiteralPath $readyPath) -or
        (Get-Content -LiteralPath $readyPath -Raw) -ne $readyBeforeStop) {
        throw 'Stopping or checking the collector changed its last successful collection timestamp.'
    }
    Record-Step 'deliberate-stop-survives-independent-watchdog'
    & $installedExecutable collector start
    if ($LASTEXITCODE -ne 0) { throw 'Collector did not restart.' }
    $duplicate = Start-Process -FilePath $installedExecutable -ArgumentList 'monitor --quiet --background' -WindowStyle Hidden -PassThru
    try {
        if (!$duplicate.WaitForExit(5000)) { $duplicate.Kill(); throw 'A second background collector did not exit.' }
        if ($duplicate.ExitCode -ne 3) { throw 'A second background collector did not reject the occupied data-directory lock.' }
    }
    finally { $duplicate.Dispose() }
    Record-Step 'only-one-background-collector-per-data-directory'

    # Give the update a distinct hash while retaining a working Windows executable.
    $knownGoodHash = Get-Sha256Hex $installedExecutable
    $updatedExecutable = Join-Path $testRoot 'updated.exe'
    Copy-Item -LiteralPath (Join-Path $packageDirectory 'octetledger.exe') -Destination $updatedExecutable
    Add-Content -LiteralPath $updatedExecutable -Value 'OctetLedger lifecycle update overlay' -Encoding Ascii
    & $updatedExecutable version
    if ($LASTEXITCODE -ne 0) { throw 'The distinct update fixture did not remain executable.' }
    # Keep the existing fourth positional argument for download cleanup compatible.
    & $installScript $updatedExecutable 0 30 ''
    if ($LASTEXITCODE -ne 0) { throw 'In-place update failed.' }
    Assert-InstalledZoneMarker
    $updatedHash = Get-Sha256Hex $installedExecutable
    if ($updatedHash -eq $knownGoodHash) { throw 'Update fixture did not change the installed executable.' }
    $installedRollback = Join-Path $testLocalAppData 'Programs\OctetLedger\rollback.ps1'
    $rollbackExecutable = Join-Path $testLocalAppData 'Programs\OctetLedger\octetledger.rollback.exe'
    if (-not (Test-Path -LiteralPath $installedRollback) -or -not (Test-Path -LiteralPath $rollbackExecutable)) {
        throw 'In-place update did not retain rollback files.'
    }
    Record-Step 'in-place-update-retains-rollback'
    # Reject a broken rollback candidate before stopping or replacing the working version.
    $savedRollback = Join-Path $testRoot 'saved-rollback.exe'
    Copy-Item -LiteralPath $rollbackExecutable -Destination $savedRollback
    $invalidRollback = Join-Path $testRoot 'invalid-rollback.exe'
    Set-Content -LiteralPath $invalidRollback -Value 'invalid executable' -Encoding Ascii
    Copy-ItemWithRetry $invalidRollback $rollbackExecutable
    $rollbackRejected = $false
    try { & $installedRollback } catch { $rollbackRejected = $true }
    if (-not $rollbackRejected -or (Get-Sha256Hex $installedExecutable) -ne $updatedHash) {
        throw 'Invalid rollback candidate changed the working executable.'
    }
    $status = & $installedExecutable collector status 2>&1
    if (($status -join "`n") -notmatch 'Running|first collection pending') {
        throw 'Invalid rollback candidate stopped the working collector.'
    }
    # Version-only validation is insufficient: this real candidate deliberately rejects the current database.
    $fixtureRuntime = switch ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()) {
        'X64' { 'win-x64' }
        'Arm64' { 'win-arm64' }
        default { throw 'Lifecycle rollback fixture requires native Windows x64 or ARM64.' }
    }
    $candidateDirectory = Join-Path $testRoot 'incompatible-rollback'
    if ($RollbackFixtureExecutable) {
        New-Item -ItemType Directory -Path $candidateDirectory | Out-Null
        Copy-Item -LiteralPath $RollbackFixtureExecutable -Destination (Join-Path $candidateDirectory 'OctetLedger.RollbackCandidate.exe')
    } else {
        & dotnet publish (Join-Path $PSScriptRoot 'validation-rollback/OctetLedger.RollbackCandidate.csproj') `
            --configuration Release --runtime $fixtureRuntime --self-contained true `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true --artifacts-path (Join-Path $testRoot 'build') --output $candidateDirectory --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Unable to build the real incompatible rollback fixture; .NET 10 SDK is required.' }
    }
    $candidateExecutable = Join-Path $candidateDirectory 'OctetLedger.RollbackCandidate.exe'
    & $candidateExecutable database seed (Join-Path $testDataDirectory 'octetledger.db')
    if ($LASTEXITCODE -ne 0) { throw 'Unable to seed persistent statistics for update validation.' }
    $settingsPath = Join-Path $testDataDirectory 'settings.json'
    '{"CheckForUpdates":false,"AutomaticBackups":false,"RetentionRawDays":90,"MonthlyBudgetBytes":1234567}' |
        Set-Content -LiteralPath $settingsPath -Encoding UTF8
    $settingsHash = Get-Sha256Hex $settingsPath
    $workerBeforeTimeout = Get-Content -LiteralPath (Join-Path $testDataDirectory 'collector.pid') -Raw
    # Give the healthy collector time to stop and restart on slower Windows runners.
    $candidateTimeoutSeconds = 10
    Test-CandidateFailure 'install' 'hang-version' { & $installScript -Source $candidateExecutable -ExecutableTimeoutSeconds $candidateTimeoutSeconds } $updatedHash
    if ((Get-Content -LiteralPath (Join-Path $testDataDirectory 'collector.pid') -Raw) -ne $workerBeforeTimeout) {
        throw 'A staged-version timeout interrupted the working collector.'
    }
    Test-CandidateFailure 'install' 'fail-install' { & $installScript -Source $candidateExecutable -ExecutableTimeoutSeconds $candidateTimeoutSeconds } $updatedHash
    Test-CandidateFailure 'install' 'hang-install' { & $installScript -Source $candidateExecutable -ExecutableTimeoutSeconds $candidateTimeoutSeconds } $updatedHash

    . (Join-Path $packageDirectory 'process.ps1')
    $env:OCTETLEDGER_VALIDATION_MODE = 'echo'
    try {
        $arguments = @('argument with spaces', 'embedded"quote', 'ending\', '')
        $echo = Invoke-OctetLedgerExecutable $candidateExecutable $arguments 5
        if ($echo.Output -cne ($arguments -join "`n")) { throw 'Native argument boundaries were changed.' }
    }
    finally { Remove-Item Env:OCTETLEDGER_VALIDATION_MODE -ErrorAction SilentlyContinue }
    Record-Step 'native-arguments-preserve-spaces-quotes-backslashes-and-empty-values'

    Copy-ItemWithRetry $candidateExecutable $rollbackExecutable
    Test-CandidateFailure 'rollback' 'hang-check' { & $installedRollback -ExecutableTimeoutSeconds $candidateTimeoutSeconds } $updatedHash
    Test-CandidateFailure 'rollback' 'fail-install' { & $installedRollback -ExecutableTimeoutSeconds $candidateTimeoutSeconds } $updatedHash
    Test-CandidateFailure 'rollback' 'hang-install' { & $installedRollback -ExecutableTimeoutSeconds $candidateTimeoutSeconds } $updatedHash
    Copy-ItemWithRetry (Join-Path $candidateDirectory 'OctetLedger.RollbackCandidate.exe') $rollbackExecutable
    & $rollbackExecutable version
    if ($LASTEXITCODE -ne 0) { throw 'Schema-incompatible rollback fixture did not pass executable version validation.' }
    $workerBeforeRejectedRollback = Get-Content -LiteralPath (Join-Path $testDataDirectory 'collector.pid') -Raw
    $readyBeforeRejectedRollback = [DateTimeOffset]::Parse((Get-Content -LiteralPath $readyPath -Raw).Trim())
    $schemaRejected = $false
    try { & $installedRollback }
    catch { $schemaRejected = $_.Exception.Message.Contains('Restore a matching database backup explicitly before downgrading.') }
    $schemaProbeMarker = Join-Path (Split-Path -Parent $installedExecutable) 'rollback-validation-database-check'
    if (-not $schemaRejected -or -not (Test-Path -LiteralPath $schemaProbeMarker) -or
        (Get-Sha256Hex $installedExecutable) -ne $updatedHash) {
        throw 'Rollback did not reject a version-valid candidate after actually checking database compatibility.'
    }
    if ((Get-Content -LiteralPath (Join-Path $testDataDirectory 'collector.pid') -Raw) -ne $workerBeforeRejectedRollback -or
        (Test-Path -LiteralPath (Join-Path $testDataDirectory 'collector.stop')) -or
        -not (Test-Path -LiteralPath $readyPath) -or
        [DateTimeOffset]::Parse((Get-Content -LiteralPath $readyPath -Raw).Trim()) -lt $readyBeforeRejectedRollback) {
        throw 'Schema-incompatible rollback interrupted the working collector or lost its last successful collection.'
    }
    Remove-Item -LiteralPath $schemaProbeMarker -Force
    Record-Step 'version-valid-database-incompatible-rollback-rejected-without-interruption'
    Copy-ItemWithRetry $savedRollback $rollbackExecutable
    & $installedRollback
    if ($LASTEXITCODE -ne 0 -or (Get-Sha256Hex $installedExecutable) -ne $knownGoodHash) {
        throw 'Explicit rollback did not restore the previous executable.'
    }
    Assert-PreservedInstallation $knownGoodHash
    Record-Step 'reject-invalid-rollback-and-restore-previous-executable'

    # A live parent beyond the timeout must abort before collector stop or executable replacement.
    $parent = Start-Process powershell.exe -ArgumentList '-NoProfile', '-Command', 'Start-Sleep -Seconds 30' -WindowStyle Hidden -PassThru
    $parentTimeoutRejected = $false
    try {
        try {
            & $installScript -WaitForProcessId $parent.Id -WaitForProcessTimeoutSeconds 1
        }
        catch {
            $parentTimeoutRejected = $_.Exception.Message -match 'did not exit within'
        }
    }
    finally {
        Stop-Process -Id $parent.Id -Force -ErrorAction SilentlyContinue
    }
    if (-not $parentTimeoutRejected) { throw 'Installer did not fail closed when its parent remained alive.' }
    if ((Get-Sha256Hex $installedExecutable) -ne $knownGoodHash) {
        throw 'Working executable changed after a parent-process timeout.'
    }

    # A bad staged executable must be rejected before the working binary is replaced.
    $invalidExecutable = Join-Path $testRoot 'invalid.exe'
    Set-Content -LiteralPath $invalidExecutable -Value 'invalid executable' -Encoding Ascii
    $rejected = $false
    try { & $installScript -Source $invalidExecutable } catch { $rejected = $true }
    if (-not $rejected) { throw 'Installer accepted an invalid staged executable.' }
    if ((Get-Sha256Hex $installedExecutable) -ne $knownGoodHash) {
        throw 'Working executable changed after a rejected update.'
    }
    Record-Step 'reject-live-parent-and-invalid-update-without-replacement'

    # Force a failure after replacement: the installer must restore its executable backup.
    $rolledBack = $false
    try {
        $env:OCTETLEDGER_TEST_FAIL_AFTER_REPLACEMENT = '1'
        try { & $installScript -Source $updatedExecutable } catch { $rolledBack = $true; $replacementFailure = $_ }
    }
    finally {
        Remove-Item Env:OCTETLEDGER_TEST_FAIL_AFTER_REPLACEMENT -ErrorAction SilentlyContinue
    }
    if (-not $rolledBack) { throw 'Forced post-replacement update failure did not occur.' }
    if ((Get-Sha256Hex $installedExecutable) -ne $knownGoodHash) {
        throw "Installer did not restore the working executable after a post-replacement failure. Original error: $replacementFailure"
    }
    & $installedExecutable collector start
    if ($LASTEXITCODE -ne 0) { throw 'Collector did not restart after update rollback.' }
    Record-Step 'post-replacement-failure-restores-working-version'

    # Simulate an abrupt collector crash and wait for the independent scheduled watchdog.
    $collector = Get-CimInstance Win32_Process -Filter "Name='octetledger.exe'" |
        Where-Object { $_.ExecutablePath -eq $installedExecutable -and $_.CommandLine -match '--background' } |
        Select-Object -First 1
    if ($null -eq $collector) { throw 'Background collector process was not found.' }
    Stop-Process -Id $collector.ProcessId -Force
    $recovered = $false
    $recoveryTimer = [System.Diagnostics.Stopwatch]::StartNew()
    while ($recoveryTimer.Elapsed.TotalSeconds -lt 95) {
        Start-Sleep -Milliseconds 500
        $identity = (Get-Content -LiteralPath (Join-Path $testDataDirectory 'collector.pid') -Raw -ErrorAction SilentlyContinue) -split '\|'
        if ($identity.Count -gt 1 -and [int]$identity[0] -ne $collector.ProcessId) {
            $status = & $installedExecutable collector status 2>&1
            if (($status -join "`n") -match 'Collector: Running') { $recovered = $true; break }
        }
    }
    if (-not $recovered) {
        $taskDetails = (& schtasks.exe /Query /TN $watchdogTaskName /V /FO LIST 2>&1) -join "`n"
        $collectorLog = (Get-Content -LiteralPath (Join-Path $testDataDirectory 'collector.log') -ErrorAction SilentlyContinue) -join "`n"
        $deliberatelyStopped = Test-Path -LiteralPath (Join-Path $testDataDirectory 'collector.stop')
        throw "The independent watchdog did not recover the worker after a crash. Stop marker: $deliberatelyStopped`n$taskDetails`n$collectorLog"
    }
    $evidence.crashRecoverySeconds = $recoveryTimer.Elapsed.TotalSeconds
    Record-Step 'worker-crash-independent-watchdog-recovery'

    # A live but stalled worker must be replaced after successful collection becomes stale.
    if (-not ('OctetLedgerLifecycleNative' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class OctetLedgerLifecycleNative {
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")]
    public static extern bool CloseHandle(IntPtr handle);
    [DllImport("ntdll.dll")]
    public static extern int NtSuspendProcess(IntPtr handle);
}
'@
    }
    $stalledWorker = Get-CimInstance Win32_Process -Filter "Name='octetledger.exe'" |
        Where-Object { $_.ExecutablePath -eq $installedExecutable -and $_.CommandLine -match '--background' } |
        Select-Object -First 1
    if ($null -eq $stalledWorker) { throw 'No recovered worker was available for the stall scenario.' }
    $handle = [OctetLedgerLifecycleNative]::OpenProcess(0x0800, $false, $stalledWorker.ProcessId)
    if ($handle -eq [IntPtr]::Zero) { throw 'The isolated worker could not be opened for suspension.' }
    try {
        if ([OctetLedgerLifecycleNative]::NtSuspendProcess($handle) -ne 0) {
            throw 'The isolated worker could not be suspended.'
        }
    }
    finally { [OctetLedgerLifecycleNative]::CloseHandle($handle) | Out-Null }
    $lastReady = [DateTimeOffset]::Parse((Get-Content -LiteralPath $readyPath -Raw).Trim())
    $recoveredFromStall = $false
    $stallTimer = [System.Diagnostics.Stopwatch]::StartNew()
    while ($stallTimer.Elapsed.TotalSeconds -lt 285) {
        Start-Sleep -Milliseconds 500
        $identity = (Get-Content -LiteralPath (Join-Path $testDataDirectory 'collector.pid') -Raw -ErrorAction SilentlyContinue) -split '\|'
        if ($identity.Count -gt 1 -and [int]$identity[0] -ne $stalledWorker.ProcessId -and
            (Test-Path -LiteralPath $readyPath) -and
            [DateTimeOffset]::Parse((Get-Content -LiteralPath $readyPath -Raw).Trim()) -gt $lastReady) {
            $recoveredFromStall = $true
            break
        }
    }
    if (-not $recoveredFromStall) { throw 'The watchdog did not replace the stalled worker and resume successful collection.' }
    Write-Host 'Verified independent watchdog recovery after worker crash and suspension.'
    Record-Step 'stalled-live-worker-replaced-and-collection-resumed'

    & $uninstallScript
    if ($LASTEXITCODE -ne 0) { throw 'Uninstall failed.' }
    if (Test-Path -LiteralPath $installedExecutable) { throw 'Uninstall retained the installed executable.' }
    $uninstallTimer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $remainingWorkers = @(Get-CimInstance Win32_Process -Filter "Name='octetledger.exe'" |
            Where-Object { $_.ExecutablePath -eq $installedExecutable })
        $remainingLaunchers = @(Get-CimInstance Win32_Process -Filter "Name='collector-launcher.exe'" |
            Where-Object { $_.ExecutablePath -eq (Join-Path $testDataDirectory 'collector-launcher.exe') })
        if ($remainingWorkers.Count -eq 0 -and $remainingLaunchers.Count -eq 0) { break }
        Start-Sleep -Milliseconds 200
    } while ($uninstallTimer.Elapsed.TotalSeconds -lt 10)
    if ($remainingWorkers.Count -ne 0 -or $remainingLaunchers.Count -ne 0) {
        throw 'Uninstall retained an isolated collector or launcher process.'
    }
    Assert-NoCollectorRegistration 'Uninstall'
    if (Test-Path (Join-Path $testDataDirectory 'collector-launcher.exe')) { throw 'Uninstall retained the native launcher.' }
    if (-not (Test-Path -LiteralPath (Join-Path $testDataDirectory 'octetledger.db'))) {
        throw 'Uninstall did not preserve collected statistics.'
    }
    Record-Step 'uninstall-removes-executable-processes-task-and-startup-preserves-data'

    # A failed fresh installation must not leave its new executable or PATH entry behind.
    $freshFailure = $false
    try {
        $env:OCTETLEDGER_TEST_FAIL_AFTER_REPLACEMENT = '1'
        try { & $installScript } catch { $freshFailure = $true }
    }
    finally { Remove-Item Env:OCTETLEDGER_TEST_FAIL_AFTER_REPLACEMENT -ErrorAction SilentlyContinue }
    if (-not $freshFailure -or (Test-Path -LiteralPath $installedExecutable)) {
        throw 'A failed fresh installation retained the newly installed executable.'
    }
    $installDirectory = Split-Path -Parent $installedExecutable
    if (([Environment]::GetEnvironmentVariable('Path', 'User') -split ';') -contains $installDirectory) {
        throw 'A failed fresh installation retained its PATH entry.'
    }
    Record-Step 'failed-fresh-install-removes-executable-and-path'

    # A compatible legacy collector may not know about either current registration.
    & $installScript
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $installedExecutable)) { throw 'Legacy rollback setup failed.' }
    Copy-ItemWithRetry $candidateExecutable $rollbackExecutable
    $legacyHash = Get-Sha256Hex $rollbackExecutable
    $env:OCTETLEDGER_VALIDATION_MODE = 'compatible-legacy'
    try {
        & $installedRollback
        Assert-NoCollectorRegistration 'Rollback to a legacy collector'
        Assert-PreservedInstallation $legacyHash
        & $uninstallScript
        if ($LASTEXITCODE -ne 0 -or (Test-Path -LiteralPath $installedExecutable)) { throw 'Legacy fixture uninstall failed.' }
    }
    finally { Remove-Item Env:OCTETLEDGER_VALIDATION_MODE -ErrorAction SilentlyContinue }
    Record-Step 'legacy-rollback-removes-newer-registrations-preserves-data'
    $evidence.status = 'pass'
}
catch {
    $evidence.status = 'fail'
    $evidence.failure = $_.Exception.Message
    throw
}
finally {
    $env:LOCALAPPDATA = $testLocalAppData
    if (Test-Path -LiteralPath $testLocalAppData) {
        $testExecutable = Join-Path $testLocalAppData 'Programs\OctetLedger\octetledger.exe'
        if (Test-Path -LiteralPath $testExecutable) {
            try { & $testExecutable collector uninstall 2>$null | Out-Null } catch {}
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($watchdogTaskName)) {
        & schtasks.exe /Query /TN $watchdogTaskName 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) {
            & schtasks.exe /Delete /TN $watchdogTaskName /F 2>$null | Out-Null
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($startupValueName)) {
        Remove-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name $startupValueName -ErrorAction SilentlyContinue
    }
    # Kill only fixture-owned processes, including a suspended worker after a failed assertion.
    Get-CimInstance Win32_Process -Filter "Name='octetledger.exe' OR Name='collector-launcher.exe'" |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($testRoot + '\', [StringComparison]::OrdinalIgnoreCase) } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    $env:LOCALAPPDATA = $originalLocalAppData
    $env:OCTETLEDGER_TEST_FAIL_AFTER_REPLACEMENT = $originalFailureInjection
    $env:OCTETLEDGER_VALIDATION_MODE = $originalValidationMode
    $env:OCTETLEDGER_VALIDATION_PID_FILE = $originalValidationPid
    [Environment]::SetEnvironmentVariable('Path', $originalUserPath, 'User')
    $evidence.completedUtc = [DateTimeOffset]::UtcNow.ToString('O')
    if (-not [string]::IsNullOrWhiteSpace($EvidencePath)) {
        $resolvedEvidence = [System.IO.Path]::GetFullPath($EvidencePath)
        New-Item -ItemType Directory -Path (Split-Path -Parent $resolvedEvidence) -Force | Out-Null
        $evidence | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $resolvedEvidence -Encoding utf8
    }
    if (Test-Path -LiteralPath $testRoot) { Remove-Item -LiteralPath $testRoot -Recurse -Force }
    if ($evidence.status -eq 'pass') {
        $global:LASTEXITCODE = 0
    }
}
if ($evidence.status -eq 'pass') {
    exit 0
} else {
    exit 1
}
