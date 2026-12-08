using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PersonalFinance.Contracts.Reports;
using PersonalFinance.Persistence.Data;

namespace PersonalFinance.Persistence;

public sealed class PostgresReportService(IReportService reports, FinanceDbContext context) : IReportService
{
    public Task<FinanceReportDto> GetSummaryAsync(Guid userId, ReportRequest request, CancellationToken cancellationToken = default) =>
        ReadAsync(token => reports.GetSummaryAsync(userId, request, token), cancellationToken);

    public Task<IReadOnlyList<BudgetReportDto>> GetMonthlyBudgetsAsync(Guid userId, int year, int month, CancellationToken cancellationToken = default) =>
        ReadAsync(token => reports.GetMonthlyBudgetsAsync(userId, year, month, token), cancellationToken);

    private async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Database.CurrentTransaction is { } current)
        {
            if (current.GetDbTransaction().IsolationLevel is not (IsolationLevel.RepeatableRead or IsolationLevel.Serializable))
                throw new InvalidOperationException("Для отчёта требуется транзакция RepeatableRead или Serializable.");
            return await read(cancellationToken);
        }

        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await context.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
        var result = await read(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
