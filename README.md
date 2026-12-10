# Система учета личных финансов

**Тема курсового проекта:** «Разработка системы учета личных финансов».

Курсовой проект на C# / .NET 10. Клиент WPF обращается к ASP.NET Core API, сервер хранит данные в PostgreSQL.

Возможности:

- регистрация и вход;
- создание, переименование и архивирование счетов;
- категории доходов и расходов;
- регистрация операций и история с фильтром по датам;
- месячные бюджеты по категориям;
- отчёты за выбранный период.

## Требования

- Windows и Visual Studio с компонентами разработки WPF и ASP.NET;
- .NET SDK 10, проверенная стабильная версия — 10.0.405;
- PostgreSQL;
- Git и PowerShell 7 (`pwsh`).
## Получение проекта

```powershell
git clone https://github.com/ImmaUnderWaterMan/personal-finance-managment-system.git
cd personal-finance-managment-system
```

Проверенная версия опубликована в `main`. Тематические ветки сохраняют историю разработки.

## Подготовка базы данных

Используйте PostgreSQL 18 или новее с UTF-8 и Unicode-правилами регистра. Для предсказуемого локального развёртывания можно создать пустую БД через pgAdmin:

```sql
CREATE DATABASE personal_finance
    TEMPLATE template0
    ENCODING 'UTF8'
    LOCALE_PROVIDER icu
    ICU_LOCALE 'und';
```

Если БД уже существует, проверьте в ней `SELECT lower('ПРОДУКТЫ') = 'продукты';` — ожидается `true`. Локаль `C` не подходит для регистронезависимого поиска кириллицы. Существующую базу с данными не удаляйте: перенос выполняется через backup в новую Unicode-БД.

После настройки подключения выполните команду миграций ниже. Она создаёт отсутствующую БД при наличии права `CREATEDB`, создаёт пустую схему или обновляет существующую. Без `CREATEDB` заранее создайте пустую `personal_finance` нужного владельца через pgAdmin либо `createdb`. Для существующих данных сначала выполните [резервное копирование](docs/database-migrations.md). Пять исходных SQL-файлов вручную повторно не запускаются.

## Настройка подключения

В Visual Studio выберите проект `PersonalFinance.Api` и команду «Управление секретами пользователя». Задайте ключ `ConnectionStrings:Finance`. Через терминал это выполняется так:

```powershell
dotnet user-secrets set "ConnectionStrings:Finance" "Host=localhost;Port=5432;Database=personal_finance;Username=postgres;Password=<ваш-пароль>" --project src/PersonalFinance.Api
```

Замените `<ваш-пароль>` своим паролем. Настройка сохраняется вне Git. Поле `users.password` содержит хеш, создаваемый `PasswordHasher`.

Для нового окружения без User Secrets можно задать подключение переменной процесса:

```powershell
$env:ConnectionStrings__Finance = 'Host=localhost;Port=5432;Database=personal_finance;Username=postgres;Password=<ваш-пароль>'
$env:DataProtection__KeyRingPath = Join-Path $env:LOCALAPPDATA 'PersonalFinance/keys'
```

Каталог ключей cookie необязателен; он позволяет явно выбрать отдельное постоянное хранилище для нового экземпляра API. Ключи и пароли не включаются в Git.
Примените схему перед первым запуском и после получения новых миграций:

```powershell
dotnet run --project src/PersonalFinance.Api -- --migrate
if ($LASTEXITCODE -ne 0) { throw 'Обновление БД не выполнено; API не запускать.' }
```

Текущая версия — 6. Повторный запуск применяет 0 миграций. История и контрольные суммы хранятся в `public.schema_migrations`; обновление старой схемы сохраняет данные. Порядок backup и восстановления: [миграции БД](docs/database-migrations.md).

## Сборка и проверки

```powershell
pwsh -File scripts/Check-Project.ps1
```

Готовое `personal-finance-managment-system.slnx` включено в репозиторий. Скрипт восстанавливает зависимости, проверяет форматирование, собирает проекты и запускает тесты. Перед проверкой выполните `dotnet --version`; итоговый прогон выполнен SDK 10.0.405. Генерация решения сохранена как совместимость со старыми копиями проекта.

Полная проверка с настоящим PostgreSQL использует настроенное подключение API:

```powershell
pwsh -File scripts/Check-Project.ps1 -UseApiUserSecrets
```

Для тестов авторизации пользователь PostgreSQL должен иметь право создавать базы. Эти тесты создают отдельную временную базу и удаляют её после проверки. Тесты репозиториев работают в транзакциях с откатом. Можно явно задать `PERSONAL_FINANCE_TEST_DB` и использовать параметр `-WithPostgres`.

## Запуск в Visual Studio

После клонирования откройте готовое `personal-finance-managment-system.slnx`. В свойствах решения настройте запуск двух проектов: `PersonalFinance.Api` и `PersonalFinance.Wpf`. Для API выберите профиль разработки.

Либо запустите два терминала:

```powershell
dotnet run --project src/PersonalFinance.Api
```

```powershell
dotnet run --project src/PersonalFinance.Wpf
```

Проверка состояния сервера: `http://localhost:5080/health`. Swagger в режиме Development: `http://localhost:5080/swagger`.

При первой регистрации создаются основной счёт и стандартные категории. Для проверки интерфейса добавьте доход, расход, месячный бюджет и выберите период отчёта.

## Запуск с Docker

API и PostgreSQL могут работать в Linux-контейнерах, WPF запускается отдельно в Windows:

```powershell
Copy-Item .env.example .env
# Задайте собственный POSTGRES_PASSWORD в локальном .env.
docker compose up -d --build
dotnet run --project src/PersonalFinance.Wpf
```

При таком запуске в Visual Studio запускайте только WPF. API уже работает в Docker на `http://localhost:5080`; PostgreSQL не публикует порт хоста. Подробности: [инструкция Docker](docs/docker-deployment.md).

06.12.2026 повторно пройдены форматирование, сборка и 185 тестов с PostgreSQL. Отдельно выполнены 18 проверок Docker, контрольный сценарий WPF и проверка восстановления демонстрационной резервной копии. См. [результаты](docs/evidence/README.md).

После issue #2 суммы, названия и даты проверяются общими правилами WPF/API. Даты новых операций ограничены текущим московским днём. Подробности: [правила валидации](docs/validation.md). Тогда пройдено 234 теста; результаты изменения находятся в `docs/evidence/issue-02/`.

После issue #1 отчёты рассчитываются агрегатными запросами PostgreSQL, история загружается страницами по 25 записей с поиском по всему набору. Тогда пройдено **252 теста** (79 модульных и 173 интеграционных). Проверены 10 000 операций и работа страниц WPF. См. [контракт истории](docs/history-pagination.md) и [результаты](docs/evidence/issue-01/validation-summary.json).

После issue #3 бюджеты месяца получаются группой: три SQL-чтения вместо перебора с отдельными запросами по категориям. Для 100 бюджетов число чтений уменьшилось с 301 до 3 при одинаковых результатах. Тогда пройден **281 тест** (102 модульных и 179 интеграционных). См. [описание бюджетов](docs/budget-module.md) и [результаты проверки](docs/evidence/issue-03/validation-summary.json).

После issue #4 сводный отчёт и список бюджетов используют один PostgreSQL-снимок `RepeatableRead`. Конкурентная запись, HTTP-маршрут, отмена и откат проверены интеграционными сценариями. Тогда пройдено **290 тестов** (102 модульных и 188 интеграционных). См. [механизм](docs/report-snapshot.md) и [результаты](docs/evidence/issue-04/validation-summary.json).

После issue #5 ограничены запросы входа и регистрации, добавлены понятные ошибки сети и сессии, сохранение исходного запроса для безопасного повтора и обработка переполнения. Тогда пройдено **314 тестов** (118 модульных и 196 интеграционных), без ошибок и пропусков. Проверено восстановление формы WPF после потери ответа. См. [надёжность и ограничения безопасности](docs/security-and-reliability.md) и [результаты](docs/evidence/issue-05/validation-summary.json).

После issue #6 схема обновляется версионируемыми SQL-миграциями, а Docker запускает API только после успешного обновления. Проверены принятие старой базы, версия 5 → 6, повтор и сохранность данных. Актуальный набор — **332 теста** (118 модульных и 214 интеграционных). См. [миграции и восстановление](docs/database-migrations.md), [проверки](docs/evidence/issue-06/validation-summary.json).

## Исполняемая версия и защита

```powershell
pwsh -NoProfile -File scripts/Publish-Wpf.ps1
```

Получателю передаётся вся папка `artifacts/publish/wpf-win-x64`; среда .NET включена в клиент. API и PostgreSQL запускаются отдельно. Подробности: [публикация WPF](docs/wpf-publication.md), [сценарий защиты](docs/defense-scenario.md).

Issue #8 проверен на новом HTTPS-клоне со стабильным SDK 10.0.405, новыми кэшами пакетов, отдельной локальной БД и пустым Docker-томом. Пройдены 332 теста, 24 локальные и 26 контейнерных проверок, а также сценарий настоящего WPF. Затем подтверждена опубликованная `main` (`d2f4ddb`): новый чистый HTTPS-клон без наложения файлов, пустые кэши, новая БД и повтор всех 332 тестов. Результат: [контроль main](docs/evidence/issue-08/published-main/published-main-verification.json). См. [границы и результаты проверки](docs/deployment-verification.md).

## Документация

- [Реестр и протоколы](stage-01.md).
- [Настройка Git](stage-02.md).
- [Интеграция модулей](stage-03.md).
- [Отладка](stage-04.md).
- [Инспекция кода](stage-05.md).
- [Архитектура](docs/architecture.md), [контракты](docs/contracts.md), [тестирование](docs/testing.md).
- [Правила Git](docs/version-control.md).
- [Изменения первоначальных требований и итоговая сверка](docs/documentation-review.md).

## Учебные проверки

```powershell
pwsh -File scripts/Show-GitConflict.ps1
pwsh -File scripts/Test-DebugScenarios.ps1
```

Первый скрипт моделирует конфликт в отдельном локальном клоне. Второй проверяет две специально подготовленные неисправности в копии исходников текущего коммита. Для повторного запуска укажите новую папку через `-Destination` либо `-Workspace`.
