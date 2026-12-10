# Контракты взаимодействия

## HTTP API v1

| Метод | Маршрут | Назначение |
|---|---|---|
| POST | `/api/v1/auth/register` | Регистрация и создание сессии |
| POST | `/api/v1/auth/login` | Вход |
| GET | `/api/v1/auth/me` | Текущий пользователь |
| POST | `/api/v1/auth/logout` | Выход |
| GET, POST | `/api/v1/accounts` | Список и создание счетов |
| PUT | `/api/v1/accounts/{id}` | Переименование |
| POST | `/api/v1/accounts/{id}/archive` | Архивирование |
| GET, POST | `/api/v1/categories` | Список и создание категорий |
| GET | `/api/v1/transactions` | Страница истории с датами и поиском |
| POST | `/api/v1/transactions` | Регистрация операции |
| GET, PUT | `/api/v1/budgets/{categoryId}/{year}/{month}` | Проверка и установка бюджета |
| GET | `/api/v1/budgets?year=...&month=...` | Бюджеты выбранного месяца |
| GET | `/api/v1/reports/summary?from=...&toExclusive=...` | Сводный отчёт |

Отдельного `GET /api/v1/accounts/{id}` нет. Метод `IAccountService.GetAsync` является частью сервисного контракта; WPF выбирает счёт из ответа списка. `PUT /api/v1/accounts/{id}` принимает только `RenameAccountRequest(Name)` и не изменяет начальный остаток. Обоснование: [ADR-009](decisions/ADR-009-documentation-alignment.md).

Технический `GET /health` проверяет подключение к PostgreSQL и не требует сессии. Swagger доступен только в режиме Development. Внутренние сервисные интерфейсы не публикуются как HTTP автоматически.

Правила сумм, дат и текстовых полей определены в [validation.md](validation.md) и реализованы общим `FinanceValidation`. Недопустимая дата новой операции возвращает `INVALID_OPERATION_DATE`, HTTP 400.

Обмен выполняется в JSON. Даты имеют вид `yyyy-MM-dd`, диапазон включает начало и исключает конец. Типы операций и состояния бюджета сериализуются строками.

История возвращает объект `TransactionPageDto`, а не массив. Параметры `from`, `toExclusive`, `search` необязательны; `page` по умолчанию 1, `pageSize` — 25 (максимум 100). Метаданные: `totalCount`, `totalPages`. Фильтры применяются ко всей истории владельца до выделения страницы. Подробности: [history-pagination.md](history-pagination.md).

Финансовые маршруты требуют cookie `PersonalFinance.Session`. `userId` берётся из авторизованного контекста; произвольный параметр запроса не меняет владельца данных.

Ошибки доменных правил возвращаются как Problem Details: `status`, `title`, `code`. Ошибки привязки модели содержат `errors`. Используются статусы 400, 401, 404, 409, 422, 429, 503 и 504. Переполнение расчёта возвращает 422 / `FINANCIAL_OVERFLOW`, временная серверная ошибка — 503 / `SERVICE_UNAVAILABLE`. Вход и регистрация ограничены независимыми IP-квотами; превышение возвращает 429 / `AUTH_RATE_LIMITED` и `Retry-After` в секундах. Защищённый маршрут при недействующей сессии возвращает 401. Подробности: [security-and-reliability.md](security-and-reliability.md).

## AccountValidationContract v1

Инициатор — `TransactionModule`, получатель — `AccountModule`. Внутрипроцессный асинхронный вызов:

```csharp
Task<ValidationResult> ValidateAsync(AccountCheckRequest request, CancellationToken cancellationToken);
```

Запрос содержит `UserId` и `AccountId`. Успех: `IsValid = true`. Ошибки: `ACCOUNT_NOT_FOUND`, `ACCOUNT_ARCHIVED`. Проверка ограничена двумя секундами на стороне вызывающего модуля; превышение возвращается через API как `ACCOUNT_VALIDATION_TIMEOUT`, HTTP 504.

![Проверка счёта](../images/uml_3.png)

## ExpenseSummaryContract v1

Инициатор — `BudgetModule`, получатель — `TransactionModule`.

```csharp
Task<ExpenseSummaryResult> GetTotalAsync(ExpenseSummaryRequest request, CancellationToken cancellationToken);
```

Запрос содержит пользователя, категорию и период. Успех: `Success = true`, `Total >= 0`. При ошибке `Total = null`. Возможные ошибки: `CATEGORY_NOT_FOUND`, `INVALID_CATEGORY_TYPE`, `INVALID_PERIOD`. Срок ожидания — две секунды; превышение возвращается как `EXPENSE_QUERY_TIMEOUT`, HTTP 504.

![Получение расходов](../images/uml_4.png)

Автоматические повторы внутренних вызовов не выполняются. Отмена вызывающей стороны передаётся как отмена, а не как таймаут. Версии контрактов фиксируются интерфейсами и документацией; `v1` внутреннего протокола не является отдельным HTTP-маршрутом.

## Групповой запрос расходов

`IExpenseQueryService` дополнен методом для общего списка бюджетов. Прежний `GetTotalAsync` и проверки отдельной категории сохранены.

```csharp
Task<ExpenseTotalsResult> GetTotalsAsync(
    ExpenseTotalsRequest request, CancellationToken cancellationToken);
```

`ExpenseTotalsRequest` содержит `UserId`, `From`, `ToExclusive`. Успешный ответ: `Success = true`, `Totals` — уникальные идентификаторы категорий с неотрицательными суммами. Категории без расходов не включаются. Пустой список — успешный результат. Некорректный период возвращает `Success = false`, `Totals = null`, `ErrorCode = INVALID_PERIOD`.

`BudgetModule` ограничивает один групповой вызов двумя секундами; `EXPENSE_QUERY_TIMEOUT` соответствует HTTP 504. Ошибки, некорректные результаты и отмена не превращаются в нулевые расходы. Это расширение внутреннего контракта, а не новый HTTP-маршрут. `GET /api/v1/budgets?year=...&month=...` сохраняет прежний массив `BudgetReportDto`.

## Транзакционная граница отчёта

`GET /api/v1/reports/summary` и общий список `GET /api/v1/budgets` вызывают `IReportService`, зарегистрированный через PostgreSQL-обёртку. Каждый вызов читает метаданные и агрегаты в одном `RepeatableRead`-снимке. DTO возвращается после успешного завершения чтения; ошибка или отмена не возвращает частичный отчёт. HTTP-сигнатуры и DTO сохранены. См. [report-snapshot.md](report-snapshot.md).
