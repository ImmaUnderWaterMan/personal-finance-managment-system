param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$Workspace,
    [string]$EvidenceDirectory
)

$ErrorActionPreference = 'Stop'
$SourceRoot = (Resolve-Path -LiteralPath $SourceRoot).Path
if (-not $Workspace) { $Workspace = Join-Path $SourceRoot 'artifacts/debug-training' }
if (-not $EvidenceDirectory) { $EvidenceDirectory = Join-Path $SourceRoot 'docs/evidence' }
if (Test-Path -LiteralPath $Workspace) { throw 'Папка учебной отладки уже существует. Укажите новую папку.' }
$baseline = & git -C $SourceRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Не найден исходный Git-репозиторий.' }
New-Item -ItemType Directory -Path $EvidenceDirectory -Force | Out-Null
$archive = [IO.Path]::Combine([IO.Path]::GetTempPath(), ('finance-debug-' + [Guid]::NewGuid().ToString('N') + '.zip'))
try
{
    & git -C $SourceRoot archive --format=zip --output $archive HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось получить исходники контрольного коммита.' }
    Expand-Archive -LiteralPath $archive -DestinationPath $Workspace
}
finally
{
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
}

function Invoke-ScenarioTest
{
    param([string]$Project, [string]$TestName, [string]$LogName, [int]$ExpectedExit, [string]$FailureText)
    $log = Join-Path $EvidenceDirectory $LogName
    Push-Location -LiteralPath $Workspace
    try
    {
        & dotnet test $Project --filter ('FullyQualifiedName=' + $TestName) --logger 'console;verbosity=detailed' --verbosity quiet -p:NuGetAudit=false -p:RestoreIgnoreFailedSources=true *> $log
        $result = $LASTEXITCODE
    }
    finally { Pop-Location }
    if ($result -ne $ExpectedExit) { throw ('Неожиданный результат проверки. Журнал: ' + $log) }
    if ($ExpectedExit -ne 0 -and -not [IO.File]::ReadAllText($log).Contains($FailureText))
    {
        throw ('Проверка завершилась с ошибкой по другой причине. Журнал: ' + $log)
    }
    Write-Output ($LogName + ': exit ' + $result)
}

$accountPath = Join-Path $Workspace 'src/PersonalFinance.AccountModule/AccountService.cs'
$accountBytes = [IO.File]::ReadAllBytes($accountPath)
$accountSource = [IO.File]::ReadAllText($accountPath)
if (-not $accountSource.Contains('return account.IsArchived')) { throw 'Не найдена контрольная проверка архивного счёта.' }
try
{
    [IO.File]::WriteAllText($accountPath, $accountSource.Replace('return account.IsArchived', 'return !account.IsArchived'), [Text.UTF8Encoding]::new($false))
    Invoke-ScenarioTest -Project 'tests/PersonalFinance.IntegrationTests/PersonalFinance.IntegrationTests.csproj' -TestName 'PersonalFinance.IntegrationTests.AccountTransactionTests.Archived_account_rejects_new_operation' -LogName 'stage04-account-failure.txt' -ExpectedExit 1 -FailureText 'Assert.Throws'
}
finally { [IO.File]::WriteAllBytes($accountPath, $accountBytes) }
Invoke-ScenarioTest -Project 'tests/PersonalFinance.IntegrationTests/PersonalFinance.IntegrationTests.csproj' -TestName 'PersonalFinance.IntegrationTests.AccountTransactionTests.Archived_account_rejects_new_operation' -LogName 'stage04-account-fixed.txt' -ExpectedExit 0

$budgetPath = Join-Path $Workspace 'src/PersonalFinance.BudgetModule/BudgetService.cs'
$budgetBytes = [IO.File]::ReadAllBytes($budgetPath)
$budgetSource = [IO.File]::ReadAllText($budgetPath)
if (-not $budgetSource.Contains('return (from, from.AddMonths(1));')) { throw 'Не найдена контрольная граница месяца.' }
try
{
    [IO.File]::WriteAllText($budgetPath, $budgetSource.Replace('return (from, from.AddMonths(1));', 'return (from, from.AddDays(30));'), [Text.UTF8Encoding]::new($false))
    Invoke-ScenarioTest -Project 'tests/PersonalFinance.UnitTests/PersonalFinance.UnitTests.csproj' -TestName 'PersonalFinance.UnitTests.BudgetServiceTests.Leap_year_month_has_correct_exclusive_end' -LogName 'stage04-budget-failure.txt' -ExpectedExit 1 -FailureText 'Assert.Equal'
}
finally { [IO.File]::WriteAllBytes($budgetPath, $budgetBytes) }
Invoke-ScenarioTest -Project 'tests/PersonalFinance.UnitTests/PersonalFinance.UnitTests.csproj' -TestName 'PersonalFinance.UnitTests.BudgetServiceTests.Leap_year_month_has_correct_exclusive_end' -LogName 'stage04-budget-fixed.txt' -ExpectedExit 0

[IO.File]::WriteAllText((Join-Path $EvidenceDirectory 'stage04-debug-summary.json'), (@{
    baseline = $baseline
    date = [DateTimeOffset]::Now.ToString('o')
    account = @{ defect = 'Inverted IsArchived condition'; before = 1; after = 0 }
    budget = @{ defect = 'AddDays(30) instead of AddMonths(1)'; before = 1; after = 0 }
    sourceRestored = $true
} | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
Write-Output 'Две учебные неисправности обнаружены тестами и устранены в изолированной копии.'
