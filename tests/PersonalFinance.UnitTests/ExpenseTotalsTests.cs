using PersonalFinance.AccountModule;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.TransactionModule;
using Xunit;

namespace PersonalFinance.UnitTests;

public sealed class ExpenseTotalsTests
{
    private readonly TransactionService service = new(new InMemoryTransactionRepository(), new AccountService(new InMemoryAccountRepository()));
    private readonly Guid owner = Guid.NewGuid();
    private static readonly DateOnly From = new(2026, 11, 1);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Invalid_period_returns_a_failed_batch_without_totals(int days)
    {
        var result = await service.GetTotalsAsync(new(owner, From, From.AddDays(days)));
        Assert.False(result.Success);
        Assert.Null(result.Totals);
        Assert.Equal(TransactionErrorCodes.InvalidPeriod, result.ErrorCode);
    }

    [Fact]
    public async Task Missing_expenses_return_an_empty_successful_batch()
    {
        var result = await service.GetTotalsAsync(new(owner, From, From.AddMonths(1)));
        Assert.True(result.Success);
        Assert.Empty(result.Totals!);
        Assert.Null(result.ErrorCode);
    }

    [Fact]
    public async Task Empty_user_and_null_request_are_rejected()
    {
        var error = await Assert.ThrowsAsync<TransactionException>(() => service.GetTotalsAsync(new(Guid.Empty, From, From.AddMonths(1))));
        Assert.Equal(TransactionErrorCodes.InvalidUser, error.Code);
        await Assert.ThrowsAsync<ArgumentNullException>(() => service.GetTotalsAsync(null!));
    }

    [Fact]
    public async Task Caller_cancellation_is_propagated()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetTotalsAsync(new(owner, From, From.AddMonths(1)), cancellation.Token));
    }
}
