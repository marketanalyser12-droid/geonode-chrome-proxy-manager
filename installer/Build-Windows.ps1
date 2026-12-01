param([string]$CompilerPath)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/GeonodeChromeProxyManager/GeonodeChromeProxyManager.csproj'
$output = Join-Path $root 'artifacts'
$publish = Join-Path $output ("app-" + [guid]::NewGuid().ToString('N'))

if (!$CompilerPath) {
    $compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($compiler) {
        $CompilerPath = $compiler.Source
    } else {
        $CompilerPath = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'
    }
}
if (!(Test-Path -LiteralPath $CompilerPath -PathType Leaf)) {
    throw 'Install Inno Setup 6.5 or later, or pass -CompilerPath with the location of ISCC.exe.'
}

[xml]$metadata = Get-Content -LiteralPath $project
$version = $metadata.Project.PropertyGroup.Version
dotnet publish $project -c Release -r win-x64 --self-contained true -o $publish -p:DebugType=None
if ($LASTEXITCODE -ne 0) { throw 'Windows application publish failed.' }
if (!(Test-Path -LiteralPath (Join-Path $publish 'GeonodeChromeProxyManager.exe') -PathType Leaf)) {
    throw 'The published application is missing.'
}

& $CompilerPath "/DAppVersion=$version" "/DPublishDir=$publish" "/O$output" (Join-Path $PSScriptRoot 'GeonodeChromeProxyManager.iss')
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
$setup = Get-Item -LiteralPath (Join-Path $output 'Setup.exe')
if ($setup.Length -lt 1MB) { throw 'The setup file is too small to contain the self-contained application.' }
$hash = Get-FileHash -LiteralPath $setup.FullName -Algorithm SHA256
"$($hash.Hash.ToLowerInvariant())  $($setup.Name)" |
    Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS.txt') -Encoding ASCII
$setup
