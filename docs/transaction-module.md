# Модуль финансовых операций

`TransactionModule` ведёт категории, регистрирует доходы и расходы, возвращает историю и сумму расходов по категории. Контракты размещены в `PersonalFinance.Contracts.Transactions`.

## Правила

- категория принадлежит пользователю и имеет тип `Income` либо `Expense`;
- тип категории совпадает с типом операции;
- сумма положительна и точно соответствует `numeric(18,2)`;
- комментарий необязателен и ограничен 150 символами;
- период включает `From` и исключает `ToExclusive`;
- зарегистрированные операции не редактируются и не удаляются.

Для проверки счёта используется `IAccountValidationService`. Владелец определяется API. Чужие и архивные счета отклоняются.

## Повторы и сохранение

Пара `(UserId, RequestId)` уникальна. Точный повтор возвращает прежнюю операцию; изменённый — `REQUEST_CONFLICT`. Повтор сохранённой операции работает и после архивирования счёта.

`PostgresTransactionRepository` выполняет запись в транзакции, повторно проверяет состояние счёта и использует уникальное ограничение PostgreSQL. `InMemoryTransactionRepository` применяется тестами.

`IExpenseQueryService` возвращает `Success`, `Total` и `ErrorCode`. При ошибке сумма равна `null`, отсутствие расходов — успешный ноль.

Проверки: `TransactionServiceTests`, `TransactionApiTests`, `AccountTransactionTests`, `BudgetTransactionTests`, `PostgresRepositoryTests`. Запуск — в [testing.md](testing.md).
