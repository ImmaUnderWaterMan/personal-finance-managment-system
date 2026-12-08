using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using PersonalFinance.AccountModule;
using PersonalFinance.BudgetModule;
using PersonalFinance.Contracts.Reports;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Persistence;
using PersonalFinance.Persistence.Data;
using PersonalFinance.ReportModule;
using PersonalFinance.TransactionModule;
using Xunit;
using Xunit.Abstractions;

namespace PersonalFinance.IntegrationTests;

public sealed class PostgresReadPerformanceTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid stranger = Guid.NewGuid();
    private readonly QueryProbe probe = new();
    private FinanceDbContext context = null!;
    private IDbContextTransaction? transaction;
    private TransactionService transactions = null!;
    private IReportService reports = null!;
    private Guid accountId;
    private Guid expenseId;
    private Guid secondExpenseId;
    private static readonly DateOnly From = new(2026, 11, 1);
    private static readonly DateOnly To = new(2026, 12, 1);

    public async Task InitializeAsync()
    {
        var connection = Environment.GetEnvironmentVariable("PERSONAL_FINANCE_TEST_DB")
            ?? throw new InvalidOperationException("PERSONAL_FINANCE_TEST_DB не задана.");
        context = new(new DbContextOptionsBuilder<FinanceDbContext>().UseNpgsql(connection).AddInterceptors(probe).Options);
        transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        foreach (var id in new[] { owner, stranger })
            await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.users(id,email,display_name,password) VALUES ({id},{$"read-test-{id:N}@example.invalid"},{"Read test"},{"temporary-test-hash"})");
        var accounts = new AccountService(new PostgresAccountRepository(context));
        transactions = new(new PostgresTransactionRepository(context), accounts);
        reports = new PostgresReportService(new ReportService(accounts, transactions, new BudgetService(new PostgresBudgetRepository(context), transactions)), context);
        accountId = (await accounts.CreateAsync(owner, new("Основной", 1000))).Id;
        await accounts.CreateAsync(owner, new("Без операций", 200));
        expenseId = (await transactions.CreateCategoryAsync(owner, new("Еда", TransactionType.Expense))).Id;
        secondExpenseId = (await transactions.CreateCategoryAsync(owner, new("Еда", TransactionType.Expense))).Id;
        var incomeId = (await transactions.CreateCategoryAsync(owner, new("Зарплата", TransactionType.Income))).Id;
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.transactions(id,user_id,request_id,account_id,category_id,type,amount,operation_date,comment)
            SELECT gen_random_uuid(), {owner}, gen_random_uuid(), {accountId},
                CASE WHEN i % 2 = 0 THEN {incomeId} WHEN i % 4 = 1 THEN {expenseId} ELSE {secondExpenseId} END,
                CASE WHEN i % 2 = 0 THEN 0 ELSE 1 END,
                CASE WHEN i % 2 = 0 THEN 20.25 ELSE 10.10 END,
                CASE WHEN i <= 2000 THEN DATE '2026-10-31' WHEN i <= 8000 THEN DATE '2026-11-01' + (i % 15) ELSE DATE '2026-12-01' END,
                CASE WHEN i % 1999 = 0 THEN 'Маркер 100%_' ELSE 'Операция ' || i END
            FROM generate_series(1,10000) AS series(i)
            """);
        await accounts.ArchiveAsync(owner, accountId);
        var foreignAccount = await accounts.CreateAsync(stranger, new("Основной", 0));
        var foreignCategory = await transactions.CreateCategoryAsync(stranger, new("Еда", TransactionType.Expense));
        await transactions.RegisterAsync(stranger, new(Guid.NewGuid(), foreignAccount.Id, foreignCategory.Id,
            TransactionType.Expense, 999.99m, From, "Маркер 100%_"));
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

    [PostgresFact]
    public async Task Report_aggregates_10000_operations_in_SQL_without_materializing_transactions()
    {
        Assert.Equal(10000, await context.Transactions.CountAsync(t => t.UserId == owner));
        probe.Reset();
        var timer = Stopwatch.StartNew();
        var report = await reports.GetSummaryAsync(owner, new(From, To));
        timer.Stop();
        Assert.Equal(60750m, report.TotalIncome);
        Assert.Equal(30300m, report.TotalExpense);
        Assert.Equal(30450m, report.NetIncome);
        var account = Assert.Single(report.Accounts, a => a.AccountId == accountId);
        Assert.True(account.IsArchived);
        Assert.Equal(11150m, account.BalanceAtStart);
        Assert.Equal(41600m, account.BalanceAtEnd);
        Assert.Equal(200m, Assert.Single(report.Accounts, a => a.AccountId != accountId).BalanceAtEnd);
        Assert.Equal(2, report.ExpensesByCategory.Count);
        Assert.All(report.ExpensesByCategory, c => Assert.Equal(15150m, c.Amount));
        Assert.Equal(0, probe.TransactionRows);
        var aggregates = probe.Commands.Where(sql => sql.Contains("FROM transactions", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal(2, aggregates.Length);
        Assert.All(aggregates, sql => { Assert.Contains("GROUP BY", sql); Assert.Contains("sum(", sql, StringComparison.OrdinalIgnoreCase); });
        output.WriteLine("PERFORMANCE " + JsonSerializer.Serialize(new { operations = 10000, scenario = "report", transactionEntitiesMaterialized = probe.TransactionRows, databaseAggregateQueries = aggregates.Length, elapsedMilliseconds = timer.Elapsed.TotalMilliseconds }));
    }

    [PostgresFact]
    public async Task History_pages_are_bounded_stable_and_isolated_for_10000_operations()
    {
        var timer = Stopwatch.StartNew();
        var first = await transactions.GetHistoryAsync(owner, new());
        timer.Stop();
        Assert.Equal(10000, first.TotalCount);
        Assert.Equal(400, first.TotalPages);
        Assert.Equal(25, first.Items.Count);
        Assert.Equal(25, probe.TransactionRows);
        Assert.Contains(probe.Commands, sql => sql.Contains("LIMIT") && sql.Contains("OFFSET"));
        output.WriteLine("PERFORMANCE " + JsonSerializer.Serialize(new { operations = 10000, scenario = "history", pageSize = first.PageSize, returnedItems = first.Items.Count, transactionEntitiesMaterialized = probe.TransactionRows, elapsedMilliseconds = timer.Elapsed.TotalMilliseconds }));
        var second = await transactions.GetHistoryAsync(owner, new(Page: 2));
        var last = await transactions.GetHistoryAsync(owner, new(Page: 400));
        Assert.Equal(25, last.Items.Count);
        Assert.Empty(first.Items.Select(t => t.Id).Intersect(second.Items.Select(t => t.Id)));
        Assert.Empty(first.Items.Select(t => t.Id).Intersect(last.Items.Select(t => t.Id)));
        Assert.Equal(first.Items.Select(t => t.Id), (await transactions.GetHistoryAsync(owner, new())).Items.Select(t => t.Id));
        var missing = await transactions.GetHistoryAsync(owner, new(Page: 401));
        Assert.Empty(missing.Items);
        Assert.Equal(10000, missing.TotalCount);
        Assert.Single((await transactions.GetHistoryAsync(stranger, new())).Items);
    }

    [PostgresFact]
    public async Task Search_and_period_filter_the_database_before_count_and_page()
    {
        foreach (var search in new[] { "маркер", "%", "_", "100%_" })
        {
            var result = await transactions.GetHistoryAsync(owner, new(Search: search, PageSize: 2));
            Assert.Equal(5, result.TotalCount);
            Assert.Equal(2, result.Items.Count);
            var next = await transactions.GetHistoryAsync(owner, new(Search: search, Page: 2, PageSize: 2));
            Assert.Equal(5, next.TotalCount);
            Assert.Empty(result.Items.Select(t => t.Id).Intersect(next.Items.Select(t => t.Id)));
        }
        var period = await transactions.GetHistoryAsync(owner, new(From, To));
        Assert.Equal(6000, period.TotalCount);
        Assert.Equal(25, period.Items.Count);
        var combined = await transactions.GetHistoryAsync(owner, new(From, To, "маркер"));
        Assert.Equal(3, combined.TotalCount);
        Assert.Equal(3, combined.Items.Count);
        Assert.Equal(10000, (await transactions.GetHistoryAsync(owner, new(Search: "ОСНОВНОЙ"))).TotalCount);
        Assert.Equal(5000, (await transactions.GetHistoryAsync(owner, new(Search: "ЕДА"))).TotalCount);
        Assert.Empty((await transactions.GetHistoryAsync(owner, new(Search: "не найдено"))).Items);
    }

    [PostgresFact]
    public async Task Expense_total_uses_SQL_sum_and_excludes_other_periods_and_users()
    {
        var result = await transactions.GetTotalAsync(new(owner, expenseId, From, To));
        Assert.True(result.Success);
        Assert.Equal(15150m, result.Total);
        Assert.Equal(0, probe.TransactionRows);
        Assert.Contains(probe.Commands, sql => sql.Contains("sum(", StringComparison.OrdinalIgnoreCase));
        var empty = await transactions.GetTotalAsync(new(owner, secondExpenseId, new(2020, 1, 1), new(2020, 2, 1)));
        Assert.Equal(0m, empty.Total);
    }

    private sealed class QueryProbe : DbCommandInterceptor, IMaterializationInterceptor
    {
        public int TransactionRows { get; private set; }
        public List<string> Commands { get; } = [];

        public void Reset() { TransactionRows = 0; Commands.Clear(); }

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
