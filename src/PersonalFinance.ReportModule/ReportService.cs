using PersonalFinance.Contracts.Accounts;
using PersonalFinance.Contracts.Budgets;
using PersonalFinance.Contracts.Reports;
using PersonalFinance.Contracts.Transactions;

namespace PersonalFinance.ReportModule;

public sealed class ReportService(
    IAccountService accounts,
    ITransactionService transactions,
    IBudgetService budgets) : IReportService
{
    public async Task<FinanceReportDto> GetSummaryAsync(
        Guid userId,
        ReportRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureUser(userId);
        ArgumentNullException.ThrowIfNull(request);
        if (request.From >= request.ToExclusive)
        {
            throw new ReportException(ReportErrorCodes.InvalidPeriod, "Начало периода должно быть раньше конца.");
        }

        var userAccounts = await accounts.GetAllAsync(userId, cancellationToken);
        var categories = await transactions.GetCategoriesAsync(userId, cancellationToken);
        var activity = await transactions.GetReportDataAsync(userId, request.From, request.ToExclusive, cancellationToken);
        var income = activity.Accounts.Sum(a => a.Income);
        var expense = activity.Accounts.Sum(a => a.Expense);
        var categoryNames = categories.ToDictionary(c => c.Id, c => c.Name);
        var byCategory = activity.Categories
            .Select(c => new CategoryExpenseDto(c.CategoryId, categoryNames.GetValueOrDefault(c.CategoryId, "Категория недоступна"), c.Amount))
            .OrderByDescending(c => c.Amount).ThenBy(c => c.CategoryId).ToArray();
        var byAccount = activity.Accounts.ToDictionary(a => a.AccountId);
        var balances = userAccounts.Select(account =>
        {
            var totals = byAccount.GetValueOrDefault(account.Id);
            var start = account.OpeningBalance + (totals?.BalanceChangeBefore ?? 0m);
            var accountIncome = totals?.Income ?? 0m;
            var accountExpense = totals?.Expense ?? 0m;
            return new AccountBalanceDto(account.Id, account.Name, account.IsArchived,
                start, accountIncome, accountExpense, start + accountIncome - accountExpense);
        }).ToArray();

        return new(request.From, request.ToExclusive, income, expense, income - expense, byCategory, balances);
    }

    public async Task<IReadOnlyList<BudgetReportDto>> GetMonthlyBudgetsAsync(
        Guid userId,
        int year,
        int month,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureUser(userId);
        if (year < 1 || year > 9999 || month < 1 || month > 12 || (year == 9999 && month == 12))
        {
            throw new ReportException(ReportErrorCodes.InvalidPeriod, "Укажите корректный месяц с представимым концом периода.");
        }

        var categories = await transactions.GetCategoriesAsync(userId, cancellationToken);
        var result = new List<BudgetReportDto>();
        foreach (var category in categories.Where(c => c.Type == TransactionType.Expense))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var budget = await budgets.GetAsync(userId, category.Id, year, month, cancellationToken);
                result.Add(new(category.Name, budget));
            }
            catch (BudgetException exception) when (exception.Code == BudgetErrorCodes.NotFound)
            {
            }
        }

        return result.OrderBy(r => r.CategoryName, StringComparer.Ordinal).ThenBy(r => r.Budget.CategoryId).ToArray();
    }

    private static void EnsureUser(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            throw new ReportException(ReportErrorCodes.InvalidUser, "Пользователь не определен.");
        }
    }
}
