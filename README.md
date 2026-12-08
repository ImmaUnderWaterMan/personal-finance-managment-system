# Система управления личными финансами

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
- .NET SDK 10;
- PostgreSQL;
- Git и PowerShell 7 (`pwsh`).
## Получение проекта

```powershell
git clone https://github.com/ImmaUnderWaterMan/personal-finance-managment-system.git
cd personal-finance-managment-system
```

Итоговая локальная версия собрана в `main`. Тематические ветки сохраняют историю разработки. Публикация обновлённой `main` на GitHub выполняется владельцем репозитория отдельно.

## Подготовка базы данных

Создайте пустую базу. Вместо `postgres` можно указать своего пользователя PostgreSQL.

```powershell
createdb -h localhost -p 5432 -U postgres personal_finance
psql -h localhost -p 5432 -U postgres -d personal_finance -v ON_ERROR_STOP=1 -f database/001_create_accounts.sql -f database/002_create_users.sql -f database/003_create_categories.sql -f database/004_create_transactions.sql -f database/005_create_budgets.sql
```

## Настройка подключения

В Visual Studio выберите проект `PersonalFinance.Api` и команду «Управление секретами пользователя». Задайте ключ `ConnectionStrings:Finance`. Через терминал это выполняется так:

```powershell
dotnet user-secrets set "ConnectionStrings:Finance" "Host=localhost;Port=5432;Database=personal_finance;Username=postgres;Password=<ваш-пароль>" --project src/PersonalFinance.Api
```

Замените `<ваш-пароль>` своим паролем. Настройка сохраняется вне Git. Поле `users.password` содержит хеш, создаваемый `PasswordHasher`.
## Сборка и проверки

```powershell
pwsh -File scripts/Check-Project.ps1
```

Скрипт создаёт локальное решение, если оно отсутствует, восстанавливает зависимости, проверяет форматирование, собирает проекты и запускает тесты.

Полная проверка с настоящим PostgreSQL использует настроенное подключение API:

```powershell
pwsh -File scripts/Check-Project.ps1 -UseApiUserSecrets
```

Для тестов авторизации пользователь PostgreSQL должен иметь право создавать базы. Эти тесты создают отдельную временную базу и удаляют её после проверки. Тесты репозиториев работают в транзакциях с откатом. Можно явно задать `PERSONAL_FINANCE_TEST_DB` и использовать параметр `-WithPostgres`.

## Запуск в Visual Studio

После создания локального решения откройте `personal-finance-managment-system.slnx`. В свойствах решения настройте запуск двух проектов: `PersonalFinance.Api` и `PersonalFinance.Wpf`. Для API выберите профиль разработки.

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

После issue #5 ограничены запросы входа и регистрации, добавлены понятные ошибки сети и сессии, сохранение исходного запроса для безопасного повтора и обработка переполнения. Актуальный набор — **314 тестов** (118 модульных и 196 интеграционных), без ошибок и пропусков. Проверено восстановление формы WPF после потери ответа. См. [надёжность и ограничения безопасности](docs/security-and-reliability.md) и [результаты](docs/evidence/issue-05/validation-summary.json).

## Документация

- [Реестр и протоколы](stage-01.md).
- [Настройка Git](stage-02.md).
- [Интеграция модулей](stage-03.md).
- [Отладка](stage-04.md).
- [Инспекция кода](stage-05.md).
- [Архитектура](docs/architecture.md), [контракты](docs/contracts.md), [тестирование](docs/testing.md).
- [Правила Git](docs/version-control.md).

## Учебные проверки

```powershell
pwsh -File scripts/Show-GitConflict.ps1
pwsh -File scripts/Test-DebugScenarios.ps1
```

Первый скрипт моделирует конфликт в отдельном локальном клоне. Второй проверяет две специально подготовленные неисправности в копии исходников текущего коммита. Для повторного запуска укажите новую папку через `-Destination` либо `-Workspace`.
