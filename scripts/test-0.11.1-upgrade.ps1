<#
.SYNOPSIS
Exercises a ZIP upgrade from the official 0.11.1 executable with synthetic data.
.DESCRIPTION
Run in a disposable Windows profile. The old collector registers its real legacy
launchers. They may fail to run when Windows Script Host is unavailable. The test
does not modify Windows Script Host or other security settings.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$LegacyPackage,
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$FixtureExecutable,
    [Parameter(Mandatory)][string]$EvidencePath
)

$ErrorActionPreference = 'Stop'
$arch = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$legacyHashes = @{
    x64 = 'cc86315c41e6ab16bba46ee3b30b8fafe94936cccb80c9303978912a40da3444'
    arm64 = '7a44d37abed6b082865e07b58cb09bc8f7799bf735563b7c822de10253ffbee8'
}
$oldHash = (Get-FileHash $LegacyPackage).Hash
if ($oldHash -ne $legacyHashes[$arch]) { throw 'Use the official 0.11.1 ZIP for the native architecture.' }

$root = Join-Path ([IO.Path]::GetTempPath()) ('octetledger-0.11.1-upgrade-' + [Guid]::NewGuid().ToString('N'))
$old = Join-Path $root 'old'
$new = Join-Path $root 'new'
$local = Join-Path $root 'profile'
$directory = Join-Path $local 'Programs\OctetLedger'
$installed = Join-Path $directory 'octetledger.exe'
$data = Join-Path $local 'OctetLedger'
$database = Join-Path $data 'octetledger.db'
$settings = Join-Path $data 'settings.json'
$marker = Join-Path $data 'collector.ready'
$id = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
    [Text.Encoding]::UTF8.GetBytes($data.ToUpperInvariant()))).Substring(0, 16)
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$runName = "OctetLedger Collector $id"
$taskName = "OctetLedger Watchdog $id"
$originalLocal = $env:LOCALAPPDATA
$originalPath = [Environment]::GetEnvironmentVariable('Path', 'User')
$evidence = [ordered]@{ status = 'fail'; architecture = $arch; officialArchiveSha256 = $oldHash; steps = [Collections.Generic.List[string]]::new() }

try {
    Expand-Archive -LiteralPath $LegacyPackage -DestinationPath $old
    Expand-Archive -LiteralPath $PackagePath -DestinationPath $new
    New-Item -ItemType Directory $directory,$data -Force | Out-Null
    Copy-Item "$old\octetledger.exe" $installed
    $env:LOCALAPPDATA = $local
    $probe = Join-Path $root 'probe.vbs'
    'WScript.Echo "engine available"' | Set-Content $probe -Encoding Ascii
    $probeOutput = & cscript.exe //nologo $probe 2>&1
    $evidence.legacyScriptEngineAvailable = $LASTEXITCODE -eq 0 -and $probeOutput -contains 'engine available'
    $evidence.legacyScriptProbe = $probeOutput -join "`n"

    '{"CheckForUpdates":false,"AutomaticBackups":false,"MonthlyBudgetBytes":1234567}' | Set-Content $settings
    $settingsHash = (Get-FileHash $settings).Hash
    & $installed collect
    if ($LASTEXITCODE -ne 0) { throw 'The old executable could not collect into its fixture database.' }
    & $FixtureExecutable database seed $database
    if ($LASTEXITCODE -ne 0) { throw 'Could not seed SQLite statistics.' }
    $legacyInstall = & $installed collector install 2>&1
    $evidence.legacyCollectorInstallExitCode = $LASTEXITCODE
    $evidence.legacyCollectorInstallOutput = $legacyInstall -join "`n"
    if ((Get-ItemPropertyValue -Path $runKey -Name $runName) -notlike "*collector.vbs*" -or
        !(Test-Path (Join-Path $data 'collector.vbs')) -or !(Test-Path (Join-Path $data 'collector-watchdog.vbs'))) {
        throw 'The old executable did not produce its real launch registrations.'
    }
    $evidence.steps.Add('real-legacy-registrations-and-synthetic-history-created')

    & "$new\install.ps1"
    if ($LASTEXITCODE -ne 0 -or (& $installed version) -ne 'OctetLedger 0.12.0') { throw 'The upgrade did not install 0.12.0.' }
    $task = Get-ScheduledTask -TaskName $taskName
    if ($task.Actions.Execute -ne (Join-Path $data 'collector-launcher.exe') -or
        (Get-ItemProperty -Path $runKey).PSObject.Properties[$runName] -or @(Get-ChildItem $data -Filter '*.vbs').Count) {
        throw 'The upgrade retained a legacy launcher or did not register the native task.'
    }
    if (!(Test-Path $marker) -or (Get-FileHash $settings).Hash -ne $settingsHash -or
        (Get-FileHash "$directory\octetledger.rollback.exe").Hash -ne (Get-FileHash "$old\octetledger.exe").Hash) {
        throw 'The upgrade did not collect successfully or did not preserve settings and the rollback binary.'
    }
    & $installed database check
    if ($LASTEXITCODE -ne 0) { throw 'SQLite integrity check failed after migration.' }
    & $FixtureExecutable database verify $database
    if ($LASTEXITCODE -ne 0) { throw 'SQLite statistics were lost during the upgrade.' }
    $evidence.steps.Add('native-task-active-legacy-files-removed-settings-and-sqlite-preserved')

    if (!$evidence.legacyScriptEngineAvailable) {
        $workingHash = (Get-FileHash $installed).Hash
        $rollbackFailure = $null
        try { & "$directory\rollback.ps1" }
        catch { $rollbackFailure = $_.Exception.Message }
        $recovered = & $installed collector status
        if (!$rollbackFailure -or (Get-FileHash $installed).Hash -ne $workingHash -or
            $LASTEXITCODE -ne 0 -or ($recovered -join "`n") -notlike '*Collector: Running*') {
            throw 'A rollback to the unavailable legacy collector did not recover the working version.'
        }
        $evidence.rejectedRollback = $rollbackFailure
        $evidence.steps.Add('rollback-to-unavailable-legacy-collector-recovers-0.12.0')
    }

    & $installed collector stop
    if ($LASTEXITCODE -ne 0 -or (Test-Path "$data\collector.pid")) { throw 'The upgraded collector did not stop.' }
    & $installed collector start
    if ($LASTEXITCODE -ne 0) { throw 'The upgraded collector did not start.' }
    & "$new\uninstall.ps1"
    if ($LASTEXITCODE -ne 0 -or (Test-Path $installed) -or (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) {
        throw 'The upgraded collector did not uninstall cleanly.'
    }
    & $FixtureExecutable database verify $database
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash $settings).Hash -ne $settingsHash) { throw 'Uninstall altered the fixture data.' }
    $evidence.steps.Add('stop-start-uninstall-data-preservation')

    # Reproduce the portable layout with a real NTFS alias. This separate case does not invoke WinGet.
    $legacyTarget = Join-Path $local 'Microsoft\WinGet\Packages\legacy\octetledger.exe'
    $candidateTarget = Join-Path $local 'Microsoft\WinGet\Packages\candidate\octetledger.exe'
    $alias = Join-Path $local 'Microsoft\WinGet\Links\octetledger.exe'
    foreach ($file in $legacyTarget,$candidateTarget,$alias) {
        New-Item -ItemType Directory (Split-Path $file) -Force | Out-Null
    }
    Copy-Item "$old\octetledger.exe" $legacyTarget
    Copy-Item "$new\octetledger.exe" $candidateTarget
    New-Item -ItemType SymbolicLink -Path $alias -Target $legacyTarget | Out-Null
    & $alias collector install 2>&1 | Out-Null
    Remove-Item -LiteralPath $alias
    New-Item -ItemType SymbolicLink -Path $alias -Target $candidateTarget | Out-Null
    Set-Content -LiteralPath $candidateTarget -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3"
    $portableStatus = & $alias collector status
    $task = Get-ScheduledTask -TaskName $taskName
    if ($LASTEXITCODE -ne 0 -or ($portableStatus -join "`n") -notlike '*Collector: Running*' -or
        $task.Actions.Arguments -notlike "*$alias*" -or !(Get-Item $candidateTarget -Stream Zone.Identifier) -or
        (Get-ItemProperty -Path $runKey).PSObject.Properties[$runName]) {
        throw 'The portable alias did not migrate the registration or changed the Windows download mark.'
    }
    & $alias collector uninstall
    if ($LASTEXITCODE -ne 0) { throw 'The collector installed through the portable alias did not uninstall.' }
    $evidence.steps.Add('portable-alias-upgrade-registration-and-download-mark-preserved')
    $evidence.status = 'pass'
}
catch {
    $evidence.failure = $_.Exception.Message
    throw
}
finally {
    if (Test-Path $installed) { try { & $installed collector uninstall | Out-Null } catch {} }
    if ($alias -and (Test-Path $alias)) { try { & $alias collector uninstall | Out-Null } catch {} }
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runKey -Name $runName -ErrorAction SilentlyContinue
    $env:LOCALAPPDATA = $originalLocal
    [Environment]::SetEnvironmentVariable('Path', $originalPath, 'User')
    $evidence | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $EvidencePath
}
