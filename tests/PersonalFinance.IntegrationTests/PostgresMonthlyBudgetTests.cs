using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using PersonalFinance.AccountModule;
using PersonalFinance.BudgetModule;
using PersonalFinance.Contracts.Budgets;
using PersonalFinance.Contracts.Reports;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Persistence;
using PersonalFinance.Persistence.Data;
using PersonalFinance.ReportModule;
using PersonalFinance.TransactionModule;
using Xunit;
using Xunit.Abstractions;

namespace PersonalFinance.IntegrationTests;

public sealed class PostgresMonthlyBudgetTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid stranger = Guid.NewGuid();
    private readonly QueryProbe probe = new();
    private FinanceDbContext context = null!;
    private IDbContextTransaction? transaction;
    private AccountService accounts = null!;
    private TransactionService transactions = null!;
    private BudgetService budgets = null!;
    private PostgresBudgetRepository repository = null!;
    private IReportService reports = null!;
    private Guid accountId;
    private readonly List<Guid> categories = [];
    private static readonly DateOnly From = new(2026, 11, 1);
    private static readonly DateOnly To = new(2026, 12, 1);

    public async Task InitializeAsync()
    {
        var connection = Environment.GetEnvironmentVariable("PERSONAL_FINANCE_TEST_DB")
            ?? throw new InvalidOperationException("PERSONAL_FINANCE_TEST_DB не задана.");
        context = new(new DbContextOptionsBuilder<FinanceDbContext>().UseNpgsql(connection).AddInterceptors(probe).Options);
        transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        foreach (var id in new[] { owner, stranger })
            await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.users(id,email,display_name,password) VALUES ({id},{$"budget-batch-{id:N}@example.invalid"},{"Budget batch test"},{"temporary-test-hash"})");
        accounts = new(new PostgresAccountRepository(context));
        transactions = new(new PostgresTransactionRepository(context), accounts);
        repository = new(context);
        budgets = new(repository, transactions);
        reports = new PostgresReportService(new ReportService(accounts, transactions, budgets), context);
        accountId = (await accounts.CreateAsync(owner, new("Основной", 0))).Id;
        probe.Reset();
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (transaction is not null)
            {
                await transaction.RollbackAsync();
                await transaction.DisposeAsync();
            }
        }
        finally { if (context is not null) await context.DisposeAsync(); }
    }

    [PostgresTheory]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(100)]
    public async Task Monthly_queries_are_constant_and_match_the_previous_algorithm(int count)
    {
        await Seed(count);
        probe.Reset();
        var before = await PreviousMonthlyAlgorithm();
        var beforeCount = probe.Commands.Count;
        Assert.Equal(1 + 3 * count, beforeCount);

        probe.Reset();
        var after = await reports.GetMonthlyBudgetsAsync(owner, 2026, 11);
        var afterCount = probe.Commands.Count;
        Assert.Equal(before, after);
        Assert.Equal(count, after.Count);
        Assert.Equal(3, afterCount);
        Assert.Equal(0, probe.TransactionRows);
        Assert.Single(probe.Commands, sql => sql.Contains("GROUP BY"));
        output.WriteLine("BUDGET_QUERIES " + JsonSerializer.Serialize(new
        {
            categories = count,
            previousAlgorithmQueries = beforeCount,
            batchQueries = afterCount,
            groupedExpenseQueries = probe.Commands.Count(sql => sql.Contains("GROUP BY")),
            transactionEntitiesMaterialized = probe.TransactionRows,
            resultsMatch = true
        }));
    }

    [PostgresFact]
    public async Task Monthly_list_excludes_other_users_months_income_and_unconfigured_categories()
    {
        await Seed(3);
        var unconfigured = await transactions.CreateCategoryAsync(owner, new("Без бюджета", TransactionType.Expense));
        await Add(owner, accountId, unconfigured.Id, 999, From);
        var foreignAccount = await accounts.CreateAsync(stranger, new("Чужой", 0));
        var foreign = await transactions.CreateCategoryAsync(stranger, new("Чужая", TransactionType.Expense));
        await repository.SetAsync(new(stranger, foreign.Id, 2026, 11, 100));
        await Add(stranger, foreignAccount.Id, foreign.Id, 888, From);
        await repository.SetAsync(new(owner, categories[0], 2026, 12, 200));
        await repository.SetAsync(new(owner, categories[0], 2025, 11, 333));

        var november = await reports.GetMonthlyBudgetsAsync(owner, 2026, 11);
        Assert.Equal(3, november.Count);
        var expected = new[] { 0m, 100m, 120m };
        for (var i = 0; i < categories.Count; i++)
        {
            var item = Assert.Single(november, b => b.Budget.CategoryId == categories[i]).Budget;
            Assert.Equal(expected[i], item.Spent);
            Assert.Equal(100m - expected[i], item.Remaining);
            Assert.Equal(expected[i] > 100m ? BudgetStatus.Exceeded : BudgetStatus.WithinLimit, item.Status);
            Assert.Equal(item, await budgets.GetAsync(owner, item.CategoryId, 2026, 11));
        }
        var december = Assert.Single(await reports.GetMonthlyBudgetsAsync(owner, 2026, 12)).Budget;
        Assert.Equal(9.99m, december.Spent);
        Assert.Equal(190.01m, december.Remaining);
        Assert.Equal(333m, Assert.Single(await reports.GetMonthlyBudgetsAsync(owner, 2025, 11)).Budget.Remaining);
        Assert.Single(await reports.GetMonthlyBudgetsAsync(stranger, 2026, 11));
    }

    [PostgresFact]
    public async Task Empty_month_reads_limits_once_and_skips_grouped_expenses()
    {
        await Seed(3);
        probe.Reset();
        Assert.Empty(await reports.GetMonthlyBudgetsAsync(owner, 2027, 1));
        Assert.Single(probe.Commands);
        Assert.DoesNotContain(probe.Commands, sql => sql.Contains("transactions", StringComparison.OrdinalIgnoreCase));
    }

    private async Task Seed(int count)
    {
        for (var i = 0; i < count; i++)
        {
            var category = await transactions.CreateCategoryAsync(owner, new("Категория", TransactionType.Expense));
            categories.Add(category.Id);
            await repository.SetAsync(new(owner, category.Id, 2026, 11, 100));
            await Add(owner, accountId, category.Id, 7.25m, From.AddDays(-1));
            var spent = (i % 3) switch { 0 => 0m, 1 => 100m, _ => 120m };
            if (spent > 0) await Add(owner, accountId, category.Id, spent, From);
            await Add(owner, accountId, category.Id, 9.99m, To);
        }
        var income = await transactions.CreateCategoryAsync(owner, new("Доход", TransactionType.Income));
        await transactions.RegisterAsync(owner, new(Guid.NewGuid(), accountId, income.Id, TransactionType.Income, 9999, From, null));
    }

    private Task Add(Guid userId, Guid account, Guid category, decimal amount, DateOnly date) =>
        transactions.RegisterAsync(userId, new(Guid.NewGuid(), account, category, TransactionType.Expense, amount, date, null));

    private async Task<IReadOnlyList<BudgetReportDto>> PreviousMonthlyAlgorithm()
    {
        var expenseCategories = await transactions.GetCategoriesAsync(owner);
        var result = new List<BudgetReportDto>();
        foreach (var category in expenseCategories.Where(c => c.Type == TransactionType.Expense))
        {
            try { result.Add(new(category.Name, await budgets.GetAsync(owner, category.Id, 2026, 11))); }
            catch (BudgetException exception) when (exception.Code == BudgetErrorCodes.NotFound) { }
        }
        return result.OrderBy(r => r.CategoryName, StringComparer.Ordinal).ThenBy(r => r.Budget.CategoryId).ToArray();
    }

    private sealed class QueryProbe : DbCommandInterceptor, IMaterializationInterceptor
    {
        public List<string> Commands { get; } = [];
        public int TransactionRows { get; private set; }
        public void Reset() { Commands.Clear(); TransactionRows = 0; }

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is PersonalFinance.Persistence.Entities.Transaction) TransactionRows++;
            return entity;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
