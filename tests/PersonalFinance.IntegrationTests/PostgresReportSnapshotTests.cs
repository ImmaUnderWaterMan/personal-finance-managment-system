using System.Data;
using System.Data.Common;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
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

public sealed class PostgresReportSnapshotTests(AuthDatabaseFixture database, ITestOutputHelper output) : IClassFixture<AuthDatabaseFixture>
{
    private readonly Guid owner = Guid.NewGuid();
    private static readonly DateOnly From = new(2026, 11, 1);
    private static readonly DateOnly To = new(2026, 12, 1);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Summary_keeps_one_snapshot_while_another_connection_commits(bool useSnapshot)
    {
        var seed = await Seed();
        var probe = new ReadBarrier("FROM categories");
        await using var reader = Context(probe);
        var core = Core(reader);
        IReportService reports = useSnapshot ? new PostgresReportService(core, reader) : core;
        var pending = reports.GetSummaryAsync(owner, new(From, To));
        try
        {
            await probe.Reached.Task.WaitAsync(TestTimeout);
            using var timeout = new CancellationTokenSource(TestTimeout);
            await ChangeFinancialData(seed, timeout.Token);
        }
        finally { probe.Release(); }
        var report = await pending.WaitAsync(TestTimeout);

        if (useSnapshot)
        {
            Assert.Equal(IsolationLevel.RepeatableRead, probe.IsolationAtPause);
            AssertBefore(report, seed);
        }
        else
        {
            Assert.Equal(200m, report.TotalIncome);
            Assert.Equal(0m, report.Accounts.Sum(a => a.Income));
            Assert.False(IsConsistent(report));
        }
        Assert.Null(reader.Database.CurrentTransaction);
        var next = await new PostgresReportService(core, reader).GetSummaryAsync(owner, new(From, To));
        AssertAfter(next, seed);
        output.WriteLine("SNAPSHOT_CHECK " + JsonSerializer.Serialize(new
        {
            scenario = "summary",
            protectedRead = useSnapshot,
            writerCommittedBeforeReaderContinued = true,
            internallyConsistent = IsConsistent(report),
            totalIncome = report.TotalIncome,
            accountIncome = report.Accounts.Sum(a => a.Income),
            nextReportSeesCommittedState = true
        }));
    }

    [PostgresFact]
    public async Task Monthly_budgets_keep_limits_expenses_and_names_from_one_snapshot()
    {
        var seed = await Seed();
        var probe = new ReadBarrier("FROM transactions");
        await using var reader = Context(probe);
        var reports = new PostgresReportService(Core(reader), reader);
        var pending = reports.GetMonthlyBudgetsAsync(owner, 2026, 11);
        try
        {
            await probe.Reached.Task.WaitAsync(TestTimeout);
            using var timeout = new CancellationTokenSource(TestTimeout);
            await using var writer = Context();
            await using var transaction = await writer.Database.BeginTransactionAsync(timeout.Token);
            await new PostgresBudgetRepository(writer).SetAsync(new(owner, seed.Expense, 2026, 11, 200), timeout.Token);
            await Transactions(writer).RegisterAsync(owner, new(Guid.NewGuid(), seed.Account, seed.Expense,
                TransactionType.Expense, 25, From, null), timeout.Token);
            await writer.Categories.Where(c => c.UserId == owner && c.Id == seed.Expense)
                .ExecuteUpdateAsync(update => update.SetProperty(c => c.Name, "После изменения"), timeout.Token);
            await transaction.CommitAsync(timeout.Token);
        }
        finally { probe.Release(); }

        var frozen = Assert.Single(await pending.WaitAsync(TestTimeout));
        Assert.Equal("Расходы", frozen.CategoryName);
        Assert.Equal(new(seed.Expense, 2026, 11, 100, 10, 90, BudgetStatus.WithinLimit), frozen.Budget);
        var next = Assert.Single(await reports.GetMonthlyBudgetsAsync(owner, 2026, 11));
        Assert.Equal("После изменения", next.CategoryName);
        Assert.Equal(new(seed.Expense, 2026, 11, 200, 35, 165, BudgetStatus.WithinLimit), next.Budget);
        Assert.Null(reader.Database.CurrentTransaction);
        output.WriteLine("SNAPSHOT_CHECK " + JsonSerializer.Serialize(new
        {
            scenario = "monthly-budgets",
            protectedRead = true,
            writerCommittedBeforeReaderContinued = true,
            snapshotLimit = frozen.Budget.Limit,
            snapshotSpent = frozen.Budget.Spent,
            nextLimit = next.Budget.Limit,
            nextSpent = next.Budget.Spent,
            metadataFromSameSnapshot = true
        }));
    }

    [PostgresFact]
    public async Task HTTP_report_uses_the_registered_snapshot_service()
    {
        var seed = await Seed();
        var probe = new ReadBarrier("FROM categories");
        await using var factory = new AuthApiFactory(database.ConnectionString, services =>
        {
            services.AddDbContext<FinanceDbContext>(options => options.AddInterceptors(probe));
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthenticationHandler.SchemeName;
                options.DefaultChallengeScheme = TestAuthenticationHandler.SchemeName;
            }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.SchemeName, _ => { });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthenticationHandler.UserHeader, owner.ToString());
        using (var scope = factory.Services.CreateScope())
            Assert.IsType<PostgresReportService>(scope.ServiceProvider.GetRequiredService<IReportService>());
        const string path = "/api/v1/reports/summary?from=2026-11-01&toExclusive=2026-12-01";
        var pending = client.GetAsync(path);
        try
        {
            await probe.Reached.Task.WaitAsync(TestTimeout);
            using var timeout = new CancellationTokenSource(TestTimeout);
            await ChangeFinancialData(seed, timeout.Token);
        }
        finally { probe.Release(); }

        using var response = await pending.WaitAsync(TestTimeout);
        response.EnsureSuccessStatusCode();
        AssertBefore((await response.Content.ReadFromJsonAsync<FinanceReportDto>())!, seed);
        var next = (await client.GetFromJsonAsync<FinanceReportDto>(path))!;
        AssertAfter(next, seed);
        Assert.Equal(IsolationLevel.RepeatableRead, probe.IsolationAtPause);
        output.WriteLine("SNAPSHOT_CHECK " + JsonSerializer.Serialize(new
        {
            scenario = "http-summary",
            protectedRead = true,
            writerCommittedBeforeReaderContinued = true,
            productionRegistrationVerified = true,
            responseInternallyConsistent = true,
            nextReportSeesCommittedState = true
        }));
    }

    [PostgresFact]
    public async Task Cancellation_releases_the_snapshot_and_the_context_can_read_again()
    {
        var seed = await Seed();
        var probe = new ReadBarrier("FROM categories");
        await using var context = Context(probe);
        var reports = new PostgresReportService(Core(context), context);
        using var cancellation = new CancellationTokenSource();
        var pending = reports.GetSummaryAsync(owner, new(From, To), cancellation.Token);
        try
        {
            await probe.Reached.Task.WaitAsync(TestTimeout);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestTimeout));
        }
        finally { probe.Release(); }
        Assert.Null(context.Database.CurrentTransaction);
        AssertBefore(await reports.GetSummaryAsync(owner, new(From, To)), seed);
    }

    [PostgresFact]
    public async Task Owned_snapshot_rejects_writes_and_rolls_back_after_failure()
    {
        var seed = await Seed();
        await using var context = Context();
        var category = Guid.NewGuid();
        var writeAttempt = new ReportAction(async token =>
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO public.categories(id,user_id,name,type) VALUES ({category},{owner},{"Unexpected write"},1)", token);
            return EmptyReport();
        });
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            new PostgresReportService(writeAttempt, context).GetSummaryAsync(owner, new(From, To)));
        Assert.Equal("25006", error.SqlState);
        Assert.Null(context.Database.CurrentTransaction);
        Assert.False(await context.Categories.AnyAsync(c => c.Id == category));
        var accounts = new AccountService(new PostgresAccountRepository(context));
        Assert.Equal("После ошибки", (await accounts.RenameAsync(owner, seed.Account, new("После ошибки"))).Name);
        var report = await new PostgresReportService(Core(context), context).GetSummaryAsync(owner, new(From, To));
        Assert.True(IsConsistent(report));
    }

    [PostgresTheory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Existing_strong_transaction_remains_owned_by_the_caller(IsolationLevel isolation)
    {
        await Seed();
        await using var context = Context();
        await using var transaction = await context.Database.BeginTransactionAsync(isolation);
        var report = await new PostgresReportService(Core(context), context).GetSummaryAsync(owner, new(From, To));
        Assert.True(IsConsistent(report));
        Assert.Same(transaction, context.Database.CurrentTransaction);
        Assert.Equal(isolation, transaction.GetDbTransaction().IsolationLevel);
        var category = Guid.NewGuid();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO public.categories(id,user_id,name,type) VALUES ({category},{owner},{"Caller write"},1)");
        await transaction.RollbackAsync();
        await using var observer = Context();
        Assert.False(await observer.Categories.AnyAsync(c => c.Id == category));
    }

    [PostgresFact]
    public async Task Existing_read_committed_transaction_cannot_silently_weaken_the_report()
    {
        await Seed();
        await using var context = Context();
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PostgresReportService(Core(context), context).GetSummaryAsync(owner, new(From, To)));
        Assert.Contains("RepeatableRead", error.Message);
        Assert.Same(transaction, context.Database.CurrentTransaction);
        Assert.True(await context.Users.AnyAsync(u => u.Id == owner));
        await transaction.RollbackAsync();
    }

    private FinanceDbContext Context(ReadBarrier? probe = null)
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>().UseNpgsql(database.ConnectionString);
        if (probe is not null) options.AddInterceptors(probe);
        return new(options.Options);
    }

    private static TransactionService Transactions(FinanceDbContext context) =>
        new(new PostgresTransactionRepository(context), new AccountService(new PostgresAccountRepository(context)),
            new TestTimeProvider(new(2026, 12, 31, 9, 0, 0, TimeSpan.Zero)));

    private static ReportService Core(FinanceDbContext context)
    {
        var transactions = Transactions(context);
        return new(new AccountService(new PostgresAccountRepository(context)), transactions,
            new BudgetService(new PostgresBudgetRepository(context), transactions));
    }

    private async Task<SeedData> Seed()
    {
        await using var context = Context();
        await using var transaction = await context.Database.BeginTransactionAsync();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO public.users(id,email,display_name,password) VALUES ({owner},{$"snapshot-{owner:N}@example.invalid"},{"Snapshot test"},{"temporary-test-hash"})");
        var accounts = new AccountService(new PostgresAccountRepository(context));
        var transactions = Transactions(context);
        var account = await accounts.CreateAsync(owner, new("До изменения", 100));
        var expense = await transactions.CreateCategoryAsync(owner, new("Расходы", TransactionType.Expense));
        var income = await transactions.CreateCategoryAsync(owner, new("Доходы", TransactionType.Income));
        await transactions.RegisterAsync(owner, new(Guid.NewGuid(), account.Id, expense.Id, TransactionType.Expense, 10, From, null));
        await new BudgetService(new PostgresBudgetRepository(context), transactions).SetAsync(owner, new(expense.Id, 2026, 11, 100));
        await transaction.CommitAsync();
        return new(account.Id, expense.Id, income.Id);
    }

    private async Task ChangeFinancialData(SeedData seed, CancellationToken cancellationToken)
    {
        await using var writer = Context();
        await using var transaction = await writer.Database.BeginTransactionAsync(cancellationToken);
        var accounts = new AccountService(new PostgresAccountRepository(writer));
        var transactions = Transactions(writer);
        var second = await accounts.CreateAsync(owner, new("Новый счёт", 50), cancellationToken);
        var category = await transactions.CreateCategoryAsync(owner, new("Новая категория", TransactionType.Expense), cancellationToken);
        await transactions.RegisterAsync(owner, new(Guid.NewGuid(), seed.Account, category.Id, TransactionType.Expense, 25, From, null), cancellationToken);
        await transactions.RegisterAsync(owner, new(Guid.NewGuid(), second.Id, seed.Income, TransactionType.Income, 200, From, null), cancellationToken);
        await accounts.RenameAsync(owner, seed.Account, new("После изменения"), cancellationToken);
        await accounts.ArchiveAsync(owner, seed.Account, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static void AssertBefore(FinanceReportDto report, SeedData seed)
    {
        Assert.True(IsConsistent(report));
        Assert.Equal(0m, report.TotalIncome);
        Assert.Equal(10m, report.TotalExpense);
        var account = Assert.Single(report.Accounts);
        Assert.Equal(seed.Account, account.AccountId);
        Assert.Equal("До изменения", account.Name);
        Assert.False(account.IsArchived);
        Assert.Equal(100m, account.BalanceAtStart);
        Assert.Equal(90m, account.BalanceAtEnd);
        Assert.Equal(seed.Expense, Assert.Single(report.ExpensesByCategory).CategoryId);
    }

    private static void AssertAfter(FinanceReportDto report, SeedData seed)
    {
        Assert.True(IsConsistent(report));
        Assert.Equal(200m, report.TotalIncome);
        Assert.Equal(35m, report.TotalExpense);
        Assert.Equal(2, report.Accounts.Count);
        var original = Assert.Single(report.Accounts, a => a.AccountId == seed.Account);
        Assert.Equal("После изменения", original.Name);
        Assert.True(original.IsArchived);
        Assert.Equal(65m, original.BalanceAtEnd);
        Assert.Equal(250m, Assert.Single(report.Accounts, a => a.AccountId != seed.Account).BalanceAtEnd);
        Assert.Equal(2, report.ExpensesByCategory.Count);
    }

    private static bool IsConsistent(FinanceReportDto report) =>
        report.TotalIncome == report.Accounts.Sum(a => a.Income) &&
        report.TotalExpense == report.Accounts.Sum(a => a.Expense) &&
        report.TotalExpense == report.ExpensesByCategory.Sum(c => c.Amount) &&
        report.NetIncome == report.TotalIncome - report.TotalExpense &&
        report.NetIncome == report.Accounts.Sum(a => a.BalanceAtEnd - a.BalanceAtStart);

    private static FinanceReportDto EmptyReport() => new(From, To, 0, 0, 0, [], []);

    private sealed record SeedData(Guid Account, Guid Expense, Guid Income);

    private sealed class ReportAction(Func<CancellationToken, Task<FinanceReportDto>> action) : IReportService
    {
        public Task<FinanceReportDto> GetSummaryAsync(Guid userId, ReportRequest request, CancellationToken cancellationToken = default) => action(cancellationToken);
        public Task<IReadOnlyList<BudgetReportDto>> GetMonthlyBudgetsAsync(Guid userId, int year, int month, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ReadBarrier(string table) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool armed = true;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IsolationLevel? IsolationAtPause { get; private set; }
        public void Release() => release.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (armed && command.CommandText.Contains(table, StringComparison.OrdinalIgnoreCase))
            {
                armed = false;
                IsolationAtPause = command.Transaction?.IsolationLevel;
                Reached.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
