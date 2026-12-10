# Модули системы

| Модуль | Ответственность | Публичный контракт |
|---|---|---|
| AccountModule | Создание, список, сервисное чтение одного счёта, переименование и архивирование | `IAccountService`, `IAccountValidationService` |
| TransactionModule | Категории, операции, страницы истории, агрегаты и сумма расходов | `ITransactionService`, `IExpenseQueryService` |
| BudgetModule | Месячные лимиты, их выполнение и групповое получение | `IBudgetService` |
| ReportModule | Сводный отчёт и список месячных бюджетов | `IReportService` |

Технические проекты:

- `PersonalFinance.Contracts` — сервисные интерфейсы, DTO, коды ошибок и общие правила `Contracts.Validation`;
- `PersonalFinance.Persistence` — EF Core, сущности и репозитории PostgreSQL;
- `PersonalFinance.Api` — HTTP-маршруты, авторизация и обработка ошибок;
- `PersonalFinance.Wpf` — интерфейс Windows и HTTP-клиент.

`TransactionModule` проверяет доступность счёта через `IAccountValidationService`. `BudgetModule` получает расходы через `IExpenseQueryService`. `ReportModule` собирает сведения через публичные сервисы трёх модулей.

Подробности: [счета](account-module.md), [операции](transaction-module.md), [бюджеты](budget-module.md), [отчёты](report-module.md).

`PostgresReportService` в Persistence обеспечивает транзакционную границу `IReportService`. Обычный `ReportService` собирает DTO через контракты модулей; API связывает его с обёрткой и общим scoped `FinanceDbContext`. См. [снимок отчёта](report-snapshot.md).

`PersonalFinance.Api` ограничивает частоту входа и регистрации. `PersonalFinance.Wpf` обрабатывает сетевые ошибки и сессии; `TransactionSubmission` хранит неизменяемый запрос неподтверждённой операции. Эти технические классы не добавляют новый функциональный модуль. См. [надёжность](security-and-reliability.md).

`DatabaseSchemaMigrator` в Persistence выполняет версионируемые SQL-миграции. API предоставляет отдельный режим `--migrate`; Compose запускает его перед HTTP-сервером. Это техническая часть хранения данных. См. [обновление схемы](database-migrations.md).
