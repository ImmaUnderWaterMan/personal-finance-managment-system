# Зависимости

## Внутренние

| Проект | Прямые `ProjectReference` |
|---|---|
| Contracts | Нет |
| Wpf | Contracts |
| AccountModule | Contracts |
| TransactionModule | Contracts |
| BudgetModule | Contracts |
| ReportModule | Contracts |
| Persistence | AccountModule, TransactionModule, BudgetModule |
| Api | Persistence, ReportModule |

`Contracts` доступен Persistence и API транзитивно. API связывает интерфейсы и реализации через внедрение зависимостей. Функциональные модули не обращаются к внутренним классам друг друга. Интерфейсы репозиториев объявлены в своих модулях; Persistence реализует их и `IReportService` для согласованного снимка.

Модульные тесты напрямую ссылаются на AccountModule, TransactionModule и BudgetModule; интеграционные — также на Api. Оба проекта включают настоящие `FinanceApi.cs` и `TransactionSubmission.cs` как связанные исходные файлы. Сервисы отчётов проверяются интеграционным проектом.

## Внешние

- .NET 10 и WPF;
- ASP.NET Core, cookie-аутентификация и `PasswordHasher`;
- Entity Framework Core и провайдер Npgsql;
- PostgreSQL;
- OpenAPI и Swagger UI;
- xUnit, Microsoft.NET.Test.Sdk и Microsoft.AspNetCore.Mvc.Testing;
- Git и Visual Studio.

Точные версии NuGet-пакетов находятся в `.csproj`, версия `dotnet-ef` — в `dotnet-tools.json`.
