# Модели данных для обмена

Исходные определения находятся в `src/PersonalFinance.Contracts/`. DTO реализованы как C# `record`. HTTP-запросы и ответы отделены от внутренних моделей межмодульных вызовов.

| Раздел | Модели |
|---|---|
| Auth | `AuthRequest`, `RegisterRequest`, `UserDto` |
| Accounts | `AccountDto`, `CreateAccountRequest`, `RenameAccountRequest`, `AccountCheckRequest`, `ValidationResult` |
| Transactions | `CategoryDto`, `CreateCategoryRequest`, `CreateTransactionRequest`, `TransactionDto`, `TransactionHistoryRequest`, `TransactionPageDto`, `AccountActivityDto`, `CategoryTotalDto`, `TransactionReportDataDto`, `ExpenseSummaryRequest`, `ExpenseSummaryResult`, `ExpenseTotalsRequest`, `ExpenseTotalsResult` |
| Budgets | `SetBudgetRequest`, `BudgetDto`, `BudgetSummaryDto` |
| Reports | `ReportRequest`, `CategoryExpenseDto`, `AccountBalanceDto`, `FinanceReportDto`, `BudgetReportDto` |

Идентификаторы представлены `Guid`, суммы — `decimal`, финансовые даты — `DateOnly`.

Внутри сервера используются `AccountCheckRequest`, `ValidationResult`, `ExpenseSummaryRequest`, `ExpenseSummaryResult`, `ExpenseTotalsRequest`, `ExpenseTotalsResult`, `AccountActivityDto`, `CategoryTotalDto` и `TransactionReportDataDto`. `ReportRequest` собирается API из параметров периода. Общая модель `BudgetSummaryDto` применяется и в HTTP-ответах, и в `IBudgetService.GetMonthlyAsync`. Клиент получает `TransactionPageDto`, `FinanceReportDto` и бюджетные DTO; EF-сущности в эти ответы не включаются.

```csharp
public record CreateTransactionRequest(
    Guid RequestId,
    Guid AccountId,
    Guid CategoryId,
    TransactionType Type,
    decimal Amount,
    DateOnly OperationDate,
    string? Comment);
```

`RequestId` сохраняется клиентом при повторной отправке одной операции. Новый идентификатор обозначает новую операцию. Повтор прежнего идентификатора с другими данными возвращает `REQUEST_CONFLICT`.

`TransactionType`: `Income`, `Expense`. `BudgetStatus`: `WithinLimit`, `Exceeded`.

`UserDto` не содержит пароль или его хеш. EF-сущности не передаются клиенту.

Общие проверки DTO при выполнении операций находятся в `PersonalFinance.Contracts.Validation.FinanceValidation`; правила приведены в [validation.md](validation.md). Новые операции ограничены текущим московским днём.

`TransactionPageDto` содержит `Items`, `Page`, `PageSize`, `TotalCount` и вычисляемый `TotalPages`. `TransactionReportDataDto` передаёт агрегаты по счетам и категориям; это внутренний контракт модулей, а не неограниченный список операций. См. [history-pagination.md](history-pagination.md).

`ExpenseTotalsResult` содержит `Success`, `Totals` (`IReadOnlyList<CategoryTotalDto>?`) и `ErrorCode`. Пустой успешный список означает отсутствие расходов за период; `null` при ошибке не подменяется нулём. Контракт используется для группового расчёта бюджетов месяца.
