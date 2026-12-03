# Зависимости

## Внутренние

| Проект | Зависит от |
|---|---|
| Wpf | Contracts |
| AccountModule | Contracts |
| TransactionModule | Contracts |
| BudgetModule | Contracts |
| ReportModule | Contracts |
| Persistence | Contracts, AccountModule, TransactionModule, BudgetModule |
| Api | Persistence, ReportModule; остальные проекты доступны через зависимости |

API связывает интерфейсы и реализации через внедрение зависимостей. Функциональные модули не обращаются к внутренним классам друг друга.

## Внешние

- .NET 10 и WPF;
- ASP.NET Core, cookie-аутентификация и `PasswordHasher`;
- Entity Framework Core и провайдер Npgsql;
- PostgreSQL;
- OpenAPI и Swagger UI;
- xUnit, Microsoft.NET.Test.Sdk и Microsoft.AspNetCore.Mvc.Testing;
- Git и Visual Studio.

Точные версии NuGet-пакетов находятся в `.csproj`, версия `dotnet-ef` — в `dotnet-tools.json`.
