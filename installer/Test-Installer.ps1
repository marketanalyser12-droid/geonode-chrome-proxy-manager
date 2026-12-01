param(
    [string]$SetupPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/Setup.exe'),
    [string]$TestRoot = (Join-Path ([IO.Path]::GetTempPath()) ("geonode-smoke-" + [guid]::NewGuid().ToString('N')))
)

$ErrorActionPreference = 'Stop'
$setup = (Resolve-Path -LiteralPath $SetupPath).Path
[IO.Directory]::CreateDirectory($TestRoot) | Out-Null
$TestRoot = (Resolve-Path -LiteralPath $TestRoot).Path
$registryInno = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{D94A7A15-7580-43B5-A9E5-9406A76B3D76}_is1'
if (Test-Path -LiteralPath $registryInno) {
    throw 'The installer smoke test requires a Windows account where the application is not installed.'
}
$target = Join-Path $TestRoot 'Installed app'
$appPath = Join-Path $target 'GeonodeChromeProxyManager.exe'
$app = $null
$uninstaller = Join-Path $target 'unins000.exe'

try {
    $install = Start-Process -FilePath $setup -ArgumentList @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOICONS',
        "/DIR=`"$target`"", "/LOG=`"$TestRoot\install.log`""
    ) -WindowStyle Hidden -Wait -PassThru
    if ($install.ExitCode -ne 0) { throw "Installer exited with code $($install.ExitCode)." }
    foreach ($file in @($appPath, (Join-Path $target 'coreclr.dll'), (Join-Path $target 'Chrome extension/manifest.json'), $uninstaller)) {
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Installed file missing: $file" }
    }
    if (!(Test-Path -LiteralPath $registryInno)) { throw 'Uninstall registration missing.' }
    Write-Host 'PASS silent install and self-contained payload'

    $app = Start-Process -FilePath $appPath -WindowStyle Hidden -PassThru
    if (!$app.WaitForInputIdle(15000) -or $app.HasExited) { throw 'The installed desktop application did not start.' }
    Write-Host 'PASS installed desktop application startup'
}
finally {
    if ($app) {
        if (!$app.HasExited) {
            [void]$app.CloseMainWindow()
            if (!$app.WaitForExit(5000)) { $app.Kill(); $app.WaitForExit() }
        }
        $app.Dispose()
    }
    if (Test-Path -LiteralPath $uninstaller) {
        $remove = Start-Process -FilePath $uninstaller -ArgumentList @(
            '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$TestRoot\uninstall.log`""
        ) -WindowStyle Hidden -Wait -PassThru
        if ($remove.ExitCode -ne 0 -or (Test-Path -LiteralPath $appPath) -or (Test-Path -LiteralPath $registryInno)) {
            throw 'Uninstall smoke test failed.'
        }
        Write-Host 'PASS silent uninstall'
    }
}
