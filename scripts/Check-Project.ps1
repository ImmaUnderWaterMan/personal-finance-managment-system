param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    [switch]$WithPostgres,
    [switch]$UseApiUserSecrets,
    [switch]$NoRestore,
    [string]$EvidenceDirectory
)

$ErrorActionPreference = 'Stop'
$SourceRoot = (Resolve-Path -LiteralPath $SourceRoot).Path
if (-not $EvidenceDirectory) { $EvidenceDirectory = Join-Path $SourceRoot 'docs/evidence' }
New-Item -ItemType Directory -Path $EvidenceDirectory -Force | Out-Null
$solution = Join-Path $SourceRoot 'personal-finance-managment-system.slnx'
$previousConnection = $env:PERSONAL_FINANCE_TEST_DB
$resultsDirectory = Join-Path $SourceRoot 'artifacts/test-results'

function Invoke-ProjectCheck
{
    param([string[]]$DotnetArguments, [string]$LogName)
    $output = @(& dotnet @DotnetArguments 2>&1)
    $result = $LASTEXITCODE
    $lines = @('$ dotnet ' + ($DotnetArguments -join ' ')) + @($output | ForEach-Object { [string]$_ }) + @('Exit code: ' + $result)
    [IO.File]::WriteAllLines((Join-Path $EvidenceDirectory $LogName), $lines, [Text.UTF8Encoding]::new($false))
    if ($result -ne 0) { throw ('Проверка завершилась с ошибкой. Журнал: ' + $LogName) }
    Write-Output ($LogName + ': exit 0')
}

Push-Location -LiteralPath $SourceRoot
try
{
    if ($UseApiUserSecrets)
    {
        [xml]$apiProjectXml = Get-Content -LiteralPath 'src/PersonalFinance.Api/PersonalFinance.Api.csproj' -Raw
        $secretsId = [string]$apiProjectXml.Project.PropertyGroup.UserSecretsId
        $path = Join-Path ([Environment]::GetFolderPath('ApplicationData')) ('Microsoft/UserSecrets/' + $secretsId + '/secrets.json')
        $settings = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        $connection = $settings.'ConnectionStrings:Finance'
        if (-not $connection) { $connection = $settings.ConnectionStrings.Finance }
        if (-not $connection) { throw 'В User Secrets не настроено подключение Finance.' }
        $env:PERSONAL_FINANCE_TEST_DB = $connection
        $WithPostgres = $true
        $settings = $null
        $connection = $null
    }
    if ($WithPostgres -and -not $env:PERSONAL_FINANCE_TEST_DB) { throw 'Задайте PERSONAL_FINANCE_TEST_DB либо используйте -UseApiUserSecrets.' }
    if (-not $WithPostgres) { $env:PERSONAL_FINANCE_TEST_DB = $null }

    if (-not (Test-Path -LiteralPath $solution))
    {
        $solutionLines = [Collections.Generic.List[string]]::new()
        $solutionLines.Add('<Solution>')
        foreach ($folder in @('src', 'tests'))
        {
            $solutionLines.Add('  <Folder Name="/' + $folder + '/">')
            foreach ($solutionProjectFile in Get-ChildItem -LiteralPath $folder -Recurse -Filter '*.csproj' -File | Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } | Sort-Object FullName)
            {
                $relativePath = [IO.Path]::GetRelativePath($SourceRoot, $solutionProjectFile.FullName).Replace('\', '/')
                $solutionLines.Add('    <Project Path="' + [System.Security.SecurityElement]::Escape($relativePath) + '" />')
            }
            $solutionLines.Add('  </Folder>')
        }
        $solutionLines.Add('</Solution>')
        [IO.File]::WriteAllLines($solution, $solutionLines, [Text.UTF8Encoding]::new($false))
        Write-Output 'Создано локальное решение с проектами src и tests.'
    }
    if (-not $NoRestore) { Invoke-ProjectCheck -DotnetArguments @('restore', $solution) -LogName 'restore.txt' }
    Invoke-ProjectCheck -DotnetArguments @('format', $solution, '--verify-no-changes', '--no-restore', '--verbosity', 'quiet') -LogName 'format.txt'
    Invoke-ProjectCheck -DotnetArguments @('build', $solution, '--no-restore', '-warnaserror', '--verbosity', 'minimal') -LogName 'build.txt'
    Invoke-ProjectCheck -DotnetArguments @('test', 'tests/PersonalFinance.UnitTests/PersonalFinance.UnitTests.csproj', '--no-build', '--no-restore', '--logger', 'console;verbosity=minimal', '--logger', 'trx;LogFileName=unit.trx', '--results-directory', $resultsDirectory) -LogName 'unit-tests.txt'
    Invoke-ProjectCheck -DotnetArguments @('test', 'tests/PersonalFinance.IntegrationTests/PersonalFinance.IntegrationTests.csproj', '--no-build', '--no-restore', '--logger', 'console;verbosity=minimal', '--logger', 'trx;LogFileName=integration.trx', '--results-directory', $resultsDirectory) -LogName 'integration-tests.txt'
    [xml]$unit = Get-Content -LiteralPath (Join-Path $resultsDirectory 'unit.trx') -Raw
    [xml]$integration = Get-Content -LiteralPath (Join-Path $resultsDirectory 'integration.trx') -Raw
    $summary = @{
        date = [DateTimeOffset]::Now.ToString('o')
        baselineCommit = (& git rev-parse HEAD)
        branch = (& git branch --show-current)
        uncommittedChanges = (@(& git status --porcelain).Count -gt 0)
        sdk = (& dotnet --version)
        targetFramework = '.NET 10'
        postgres = [bool]$WithPostgres
        unit = @{ total = [int]$unit.TestRun.ResultSummary.Counters.total; passed = [int]$unit.TestRun.ResultSummary.Counters.passed; failed = [int]$unit.TestRun.ResultSummary.Counters.failed }
        integration = @{ total = [int]$integration.TestRun.ResultSummary.Counters.total; passed = [int]$integration.TestRun.ResultSummary.Counters.passed; failed = [int]$integration.TestRun.ResultSummary.Counters.failed }
        format = 'passed'
        build = 'passed'
        sourceManifest = 'validation-sources.json'
    }
    $sourceFiles = @(& git ls-files --cached --others --exclude-standard -- '*.cs' '*.csproj' '*.sql' '*.yml' '*.ps1' '*.slnx') + @('.editorconfig', '.gitattributes', '.gitignore', 'Dockerfile', '.dockerignore')
    $manifest = @($sourceFiles | Sort-Object -Unique | ForEach-Object { @{ path = $_; sha256 = (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash } })
    [IO.File]::WriteAllText((Join-Path $EvidenceDirectory 'validation-sources.json'), (ConvertTo-Json -InputObject $manifest -Depth 4), [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText((Join-Path $EvidenceDirectory 'validation-summary.json'), ($summary | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
    Write-Output ('Пройдено тестов: ' + ($summary.unit.passed + $summary.integration.passed))
}
finally
{
    $env:PERSONAL_FINANCE_TEST_DB = $previousConnection
    Pop-Location
}
