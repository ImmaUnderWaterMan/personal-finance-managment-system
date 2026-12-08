using PersonalFinance.Contracts.Budgets;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Contracts.Validation;

namespace PersonalFinance.BudgetModule;

public sealed class BudgetService(IBudgetRepository repository, IExpenseQueryService expenses) : IBudgetService
{
    public async Task<BudgetDto> SetAsync(Guid userId, SetBudgetRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        EnsureUser(userId);
        var (from, to) = GetPeriod(request.Year, request.Month);
        if (!FinanceValidation.IsValidPositiveAmount(request.Limit))
        {
            throw new BudgetException(BudgetErrorCodes.InvalidLimit, FinanceValidation.AmountError);
        }

        await QueryExpenses(userId, request.CategoryId, from, to, cancellationToken);
        await repository.SetAsync(new(userId, request.CategoryId, request.Year, request.Month, request.Limit), cancellationToken);
        return new(request.CategoryId, request.Year, request.Month, request.Limit);
    }

    public async Task<BudgetSummaryDto> GetAsync(Guid userId, Guid categoryId, int year, int month, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureUser(userId);
        var (from, to) = GetPeriod(year, month);
        var budget = await repository.GetAsync(userId, categoryId, year, month, cancellationToken)
            ?? throw new BudgetException(BudgetErrorCodes.NotFound, "Бюджет не найден.");
        var spent = await QueryExpenses(userId, categoryId, from, to, cancellationToken);
        return Summarize(budget, spent);
    }

    public async Task<IReadOnlyList<BudgetSummaryDto>> GetMonthlyAsync(
        Guid userId, int year, int month, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureUser(userId);
        var (from, to) = GetPeriod(year, month);
        var monthly = await repository.GetMonthlyAsync(userId, year, month, cancellationToken);
        if (monthly.Count == 0) return [];

        var result = await WithExpenseTimeout(token => expenses.GetTotalsAsync(new(userId, from, to), token), cancellationToken);
        if (!result.Success || result.Totals is null)
            throw ExpenseFailure(result.ErrorCode);
        var totals = new Dictionary<Guid, decimal>();
        foreach (var total in result.Totals)
        {
            if (total.CategoryId == Guid.Empty || total.Amount < 0 || !totals.TryAdd(total.CategoryId, total.Amount))
                throw ExpenseFailure(null);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return monthly.Select(b => Summarize(b, totals.GetValueOrDefault(b.CategoryId))).ToArray();
    }

    private async Task<decimal> QueryExpenses(Guid userId, Guid categoryId, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var result = await WithExpenseTimeout(token => expenses.GetTotalAsync(new(userId, categoryId, from, to), token), cancellationToken);
        if (!result.Success || result.Total is null || result.Total < 0)
            throw ExpenseFailure(result.ErrorCode);
        return result.Total.Value;
    }

    private static async Task<T> WithExpenseTimeout<T>(Func<CancellationToken, Task<T>> query, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var result = await query(timeout.Token).WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new BudgetException(TransactionErrorCodes.ExpenseQueryTimeout,
                "Расчёт расходов не завершился за 2 секунды. Попробуйте ещё раз.");
        }
    }

    private static BudgetException ExpenseFailure(string? code) =>
        new(code ?? BudgetErrorCodes.ExpenseQueryFailed, "Не удалось получить расходы по категории.");

    private static BudgetSummaryDto Summarize(Budget budget, decimal spent) =>
        new(budget.CategoryId, budget.Year, budget.Month, budget.Limit, spent, budget.Limit - spent,
            spent > budget.Limit ? BudgetStatus.Exceeded : BudgetStatus.WithinLimit);

    private static void EnsureUser(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            throw new BudgetException(BudgetErrorCodes.InvalidUser, "Пользователь не определен.");
        }
    }

    private static (DateOnly From, DateOnly To) GetPeriod(int year, int month)
    {
        if (year < 1 || year > 9999 || month < 1 || month > 12 || (year == 9999 && month == 12))
        {
            throw new BudgetException(BudgetErrorCodes.InvalidPeriod, "Укажите месяц с представимой датой начала следующего месяца.");
        }

        var from = new DateOnly(year, month, 1);
        return (from, from.AddMonths(1));
    }
}
