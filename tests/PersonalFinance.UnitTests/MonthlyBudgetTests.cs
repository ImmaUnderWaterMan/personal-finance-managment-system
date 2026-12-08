using PersonalFinance.BudgetModule;
using PersonalFinance.Contracts.Budgets;
using PersonalFinance.Contracts.Transactions;
using Xunit;

namespace PersonalFinance.UnitTests;

public sealed class MonthlyBudgetTests
{
    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid category = Guid.NewGuid();

    [Fact]
    public async Task Monthly_read_uses_one_batch_and_preserves_zero_equal_and_exceeded_rules()
    {
        var repository = new InMemoryBudgetRepository();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        foreach (var id in new[] { category, second, third }) await repository.SetAsync(new(owner, id, 2026, 11, 100));
        await repository.SetAsync(new(Guid.NewGuid(), category, 2026, 11, 999));
        await repository.SetAsync(new(owner, category, 2026, 12, 777));
        var query = new BatchQuery { Result = new(true, [new(category, 100), new(second, 120), new(Guid.NewGuid(), 500)], null) };
        var service = new BudgetService(repository, query);

        var result = await service.GetMonthlyAsync(owner, 2026, 11);

        Assert.Equal(3, result.Count);
        Assert.Equal(new(category, 2026, 11, 100, 100, 0, BudgetStatus.WithinLimit), Assert.Single(result, b => b.CategoryId == category));
        Assert.Equal(new(second, 2026, 11, 100, 120, -20, BudgetStatus.Exceeded), Assert.Single(result, b => b.CategoryId == second));
        Assert.Equal(new(third, 2026, 11, 100, 0, 100, BudgetStatus.WithinLimit), Assert.Single(result, b => b.CategoryId == third));
        Assert.Equal(1, query.BatchCalls);
        Assert.Equal(0, query.SingleCalls);
        Assert.Equal(new(owner, new(2026, 11, 1), new(2026, 12, 1)), query.Request);
    }

    [Fact]
    public async Task Empty_month_does_not_query_expenses()
    {
        var query = new BatchQuery();
        var service = new BudgetService(new InMemoryBudgetRepository(), query);
        Assert.Empty(await service.GetMonthlyAsync(owner, 2026, 11));
        Assert.Equal(0, query.BatchCalls);
        Assert.Equal(0, query.SingleCalls);
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("failure-without-code")]
    [InlineData("missing-totals")]
    [InlineData("negative")]
    [InlineData("duplicate")]
    [InlineData("empty-category")]
    public async Task Failed_or_invalid_batch_is_not_replaced_with_zero(string scenario)
    {
        var repository = await Repository();
        ExpenseTotalsResult invalid = scenario switch
        {
            "failure" => new(false, null, "BATCH_FAILURE"),
            "failure-without-code" => new(false, null, null),
            "missing-totals" => new(true, null, null),
            "negative" => new(true, [new(category, -1)], null),
            "duplicate" => new(true, [new(category, 1), new(category, 2)], null),
            _ => new(true, [new(Guid.Empty, 1)], null)
        };
        var query = new BatchQuery { Result = invalid };
        var service = new BudgetService(repository, query);
        var error = await Assert.ThrowsAsync<BudgetException>(() => service.GetMonthlyAsync(owner, 2026, 11));
        Assert.Equal(invalid.ErrorCode ?? BudgetErrorCodes.ExpenseQueryFailed, error.Code);
        Assert.Equal(100m, (await repository.GetAsync(owner, category, 2026, 11))!.Limit);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2026, 0)]
    [InlineData(2026, 13)]
    [InlineData(9999, 12)]
    public async Task Invalid_month_is_rejected_before_reading_expenses(int year, int month)
    {
        var query = new BatchQuery();
        var service = new BudgetService(new InMemoryBudgetRepository(), query);
        var error = await Assert.ThrowsAsync<BudgetException>(() => service.GetMonthlyAsync(owner, year, month));
        Assert.Equal(BudgetErrorCodes.InvalidPeriod, error.Code);
        Assert.Equal(0, query.BatchCalls);
    }

    [Fact]
    public async Task Leap_month_passes_the_correct_half_open_period()
    {
        var repository = new InMemoryBudgetRepository();
        await repository.SetAsync(new(owner, category, 2028, 2, 100));
        var query = new BatchQuery();
        var service = new BudgetService(repository, query);
        Assert.Equal(0m, Assert.Single(await service.GetMonthlyAsync(owner, 2028, 2)).Spent);
        Assert.Equal(new(owner, new(2028, 2, 1), new(2028, 3, 1)), query.Request);
    }

    [Fact]
    public async Task Empty_user_and_cancelled_caller_are_rejected()
    {
        var query = new BatchQuery();
        var service = new BudgetService(new InMemoryBudgetRepository(), query);
        var error = await Assert.ThrowsAsync<BudgetException>(() => service.GetMonthlyAsync(Guid.Empty, 2026, 11));
        Assert.Equal(BudgetErrorCodes.InvalidUser, error.Code);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetMonthlyAsync(owner, 2026, 11, cancellation.Token));
        Assert.Equal(0, query.BatchCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Batch_timeout_cancels_the_call_without_modifying_limits(bool observeCancellation)
    {
        var repository = await Repository();
        var completion = new TaskCompletionSource<ExpenseTotalsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var query = new BatchQuery { Handler = token => observeCancellation ? completion.Task.WaitAsync(token) : completion.Task };
        var service = new BudgetService(repository, query);
        var error = await Assert.ThrowsAsync<BudgetException>(() => service.GetMonthlyAsync(owner, 2026, 11).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(TransactionErrorCodes.ExpenseQueryTimeout, error.Code);
        Assert.True(query.Token.IsCancellationRequested);
        Assert.Equal(1, query.BatchCalls);
        completion.TrySetResult(new(true, [], null));
        Assert.Equal(100m, (await repository.GetAsync(owner, category, 2026, 11))!.Limit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Caller_cancellation_is_propagated_even_if_provider_ignores_it(bool observeCancellation)
    {
        var completion = new TaskCompletionSource<ExpenseTotalsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var query = new BatchQuery { Handler = token => observeCancellation ? completion.Task.WaitAsync(token) : completion.Task };
        var service = new BudgetService(await Repository(), query);
        using var cancellation = new CancellationTokenSource();
        var operation = service.GetMonthlyAsync(owner, 2026, 11, cancellation.Token);
        await query.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.True(query.Token.IsCancellationRequested);
        completion.TrySetResult(new(true, [], null));
    }

    private async Task<InMemoryBudgetRepository> Repository()
    {
        var repository = new InMemoryBudgetRepository();
        await repository.SetAsync(new(owner, category, 2026, 11, 100));
        return repository;
    }

    private sealed class BatchQuery : IExpenseQueryService
    {
        public ExpenseTotalsResult Result { get; set; } = new(true, [], null);
        public Func<CancellationToken, Task<ExpenseTotalsResult>>? Handler { get; set; }
        public ExpenseTotalsRequest? Request { get; private set; }
        public CancellationToken Token { get; private set; }
        public int BatchCalls { get; private set; }
        public int SingleCalls { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ExpenseSummaryResult> GetTotalAsync(ExpenseSummaryRequest request, CancellationToken cancellationToken = default)
        {
            SingleCalls++;
            throw new InvalidOperationException("Monthly summaries must use the batch query.");
        }

        public Task<ExpenseTotalsResult> GetTotalsAsync(ExpenseTotalsRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            Token = cancellationToken;
            BatchCalls++;
            Started.TrySetResult();
            return Handler?.Invoke(cancellationToken) ?? Task.FromResult(Result);
        }
    }
}
