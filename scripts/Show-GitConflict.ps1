param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$Destination,
    [string]$EvidencePath
)

$ErrorActionPreference = 'Stop'
$SourceRoot = (Resolve-Path -LiteralPath $SourceRoot).Path
if (-not $Destination) { $Destination = Join-Path $SourceRoot 'artifacts/git-training' }
if (-not $EvidencePath) { $EvidencePath = Join-Path $SourceRoot 'docs/evidence/stage02-conflict.txt' }
if (Test-Path -LiteralPath $Destination) { throw 'Папка учебного репозитория уже существует. Укажите новую папку.' }
$sourceHead = & git -C $SourceRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Не найден исходный Git-репозиторий.' }
$authorName = & git -C $SourceRoot config user.name
$authorEmail = & git -C $SourceRoot config user.email
if (-not $authorName -or -not $authorEmail) { throw 'Настройте user.name и user.email для Git.' }
$lines = [Collections.Generic.List[string]]::new()
$lines.Add('Учебная копия курсового проекта. История основного репозитория не изменяется.')
$lines.Add('Исходный коммит: ' + $sourceHead)
$lines.Add('Дата: ' + [DateTimeOffset]::Now.ToString('yyyy-MM-dd HH:mm:ss zzz'))

function Invoke-TrainingGit {
    param([string[]]$GitArguments, [int]$ExpectedExit = 0)
    $lines.Add('$ git ' + ($GitArguments -join ' '))
    $output = @(& git -C $Destination @GitArguments 2>&1)
    $result = $LASTEXITCODE
    foreach ($line in $output) { $lines.Add([string]$line) }
    $lines.Add('Exit code: ' + $result)
    if ($result -ne $ExpectedExit) { throw ('Ошибка учебной команды: git ' + ($GitArguments -join ' ')) }
}

& git clone --no-hardlinks $SourceRoot $Destination
if ($LASTEXITCODE -ne 0) { throw 'Не удалось создать отдельную учебную копию.' }
Invoke-TrainingGit -GitArguments @('remote', 'remove', 'origin')
Invoke-TrainingGit -GitArguments @('config', 'user.name', $authorName)
Invoke-TrainingGit -GitArguments @('config', 'user.email', $authorEmail)
Invoke-TrainingGit -GitArguments @('config', 'commit.gpgsign', 'false')
Invoke-TrainingGit -GitArguments @('switch', '-c', 'training/base')
$example = Join-Path $Destination 'docs/training-merge.txt'
[IO.File]::WriteAllText($example, "Правила работы с ветками.`n", [Text.UTF8Encoding]::new($false))
Invoke-TrainingGit -GitArguments @('add', '--', 'docs/training-merge.txt')
Invoke-TrainingGit -GitArguments @('commit', '-m', 'docs: add merge conflict example')
Invoke-TrainingGit -GitArguments @('switch', '-c', 'training/left')
[IO.File]::WriteAllText($example, "Ветки называются по модулям.`n", [Text.UTF8Encoding]::new($false))
Invoke-TrainingGit -GitArguments @('add', '--', 'docs/training-merge.txt')
Invoke-TrainingGit -GitArguments @('commit', '-m', 'docs: describe module branches')
Invoke-TrainingGit -GitArguments @('switch', '-c', 'training/right', 'training/base')
[IO.File]::WriteAllText($example, "Перед слиянием выполняются проверки.`n", [Text.UTF8Encoding]::new($false))
Invoke-TrainingGit -GitArguments @('add', '--', 'docs/training-merge.txt')
Invoke-TrainingGit -GitArguments @('commit', '-m', 'docs: require merge checks')
Invoke-TrainingGit -GitArguments @('switch', 'training/left')
Invoke-TrainingGit -GitArguments @('merge', 'training/right') -ExpectedExit 1
Invoke-TrainingGit -GitArguments @('status', '--short')
$lines.Add('Содержимое конфликтующего файла:')
foreach ($line in [IO.File]::ReadAllLines($example)) { $lines.Add($line) }
[IO.File]::WriteAllText($example, "Ветки называются по модулям.`nПеред слиянием выполняются проверки.`n", [Text.UTF8Encoding]::new($false))
Invoke-TrainingGit -GitArguments @('add', '--', 'docs/training-merge.txt')
Invoke-TrainingGit -GitArguments @('commit', '-m', 'docs: resolve training merge conflict')
Invoke-TrainingGit -GitArguments @('diff', '--check')
Invoke-TrainingGit -GitArguments @('status', '--short')
Invoke-TrainingGit -GitArguments @('log', '--oneline', '--graph', '--decorate', '-8')
if ((& git -C $SourceRoot rev-parse HEAD) -ne $sourceHead) { throw 'Изменился исходный коммит основного репозитория.' }
$lines.Add('Основной репозиторий: HEAD не изменён. Учебный конфликт разрешён.')
New-Item -ItemType Directory -Path (Split-Path -Parent $EvidencePath) -Force | Out-Null
[IO.File]::WriteAllLines($EvidencePath, $lines, [Text.UTF8Encoding]::new($false))
Write-Output ('Учебный конфликт разрешён. Отчёт: ' + $EvidencePath)
