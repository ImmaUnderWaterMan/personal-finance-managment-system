param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    [string]$OutputDirectory,
    [string]$NuGetConfig
)

$ErrorActionPreference = 'Stop'
$sourceRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $sourceRoot 'src/PersonalFinance.Wpf/PersonalFinance.Wpf.csproj'
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $sourceRoot ('artifacts/publish/wpf-' + $Runtime) }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if ((Test-Path -LiteralPath $OutputDirectory) -and @(Get-ChildItem -LiteralPath $OutputDirectory -Force).Count -gt 0)
{
    throw 'Выберите пустую папку публикации: прежние файлы автоматически не удаляются.'
}
$restoreArguments = @('restore', $project, '--runtime', $Runtime, '-p:SelfContained=true')
if ($NuGetConfig) { $restoreArguments += @('--configfile', (Resolve-Path -LiteralPath $NuGetConfig).Path) }
& dotnet @restoreArguments
if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить зависимости WPF.' }
& dotnet publish $project --configuration Release --runtime $Runtime --self-contained true --no-restore -p:PublishSingleFile=false -p:DebugType=none --output $OutputDirectory
if ($LASTEXITCODE -ne 0) { throw 'Не удалось опубликовать WPF.' }
$sdkVersion = & dotnet --version
if ($LASTEXITCODE -ne 0) { throw 'Не удалось определить версию SDK.' }
$files = @(Get-ChildItem -LiteralPath $OutputDirectory -File -Recurse | Sort-Object FullName | ForEach-Object {
    @{
        path = [IO.Path]::GetRelativePath($OutputDirectory, $_.FullName).Replace('\', '/')
        sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    }
})
$manifest = @{ runtime = $Runtime; selfContained = $true; sdk = [string]$sdkVersion; files = $files }
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'package-manifest.json'), ($manifest | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
Write-Output ('Готово: ' + (Join-Path $OutputDirectory 'PersonalFinance.Wpf.exe'))
