param(
    [string]$Configuration = 'Release',
    [string]$Output = 'artifacts/SomePublisher.MyPlugin.API9.Unsigned.pjfcPlugin'
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$project = Join-Path $PSScriptRoot 'projectFrameCut.ExamplePlugin1.csproj'
$packageUtility = Join-Path $repoRoot 'tools/projectFrameCut.PluginPackageUtility'
$pluginId = 'SomePublisher.MyPlugin'
$pluginDll = Join-Path $PSScriptRoot "bin/$Configuration/net11.0/$pluginId.dll"
$outputPath = Join-Path $repoRoot $Output
$staging = Join-Path ([System.IO.Path]::GetTempPath()) "pjfc-example-plugin-$([guid]::NewGuid())"

dotnet build $project -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw 'Example plugin build failed.' }
if (!(Test-Path -LiteralPath $pluginDll)) { throw "Plugin assembly not found: $pluginDll" }

New-Item -ItemType Directory -Path $staging -Force | Out-Null
try {
    Copy-Item -LiteralPath $pluginDll -Destination $staging
    dotnet run --project $packageUtility -c $Configuration -- pack `
        --input $staging `
        --output $outputPath `
        --plugin-id $pluginId `
        --version 5.6.7.8 `
        --name 'A usable example plugin' `
        --author SomePublisher `
        --description 'A small plugin with one working example of every render provider.' `
        --author-url https://example.com `
        --publishing-url https://example.com
    if ($LASTEXITCODE -ne 0) { throw 'Example plugin packaging failed.' }
}
finally {
    Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
}
