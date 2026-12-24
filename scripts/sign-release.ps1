[CmdletBinding()]
param([Parameter(Mandatory)][string]$Executable)

$ErrorActionPreference = 'Stop'
$certificatePath = Join-Path ([IO.Path]::GetTempPath()) ('octetledger-signing-' + [Guid]::NewGuid().ToString('N') + '.pfx')
try {
    $signTool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" |
        Sort-Object FullName -Descending | Select-Object -First 1
    if ($null -eq $signTool) { throw 'signtool.exe was not found.' }
    [IO.File]::WriteAllBytes($certificatePath, [Convert]::FromBase64String($env:SIGNING_CERTIFICATE_BASE64))
    & $signTool.FullName sign /fd SHA256 /f $certificatePath /p $env:SIGNING_CERTIFICATE_PASSWORD `
        /tr https://timestamp.digicert.com /td SHA256 $Executable
    if ($LASTEXITCODE -ne 0) { throw "signtool sign failed with exit code $LASTEXITCODE." }
    & $signTool.FullName verify /pa /v $Executable
    if ($LASTEXITCODE -ne 0) { throw "signtool verify failed with exit code $LASTEXITCODE." }
}
finally {
    Remove-Item -LiteralPath $certificatePath -Force -ErrorAction SilentlyContinue
}
