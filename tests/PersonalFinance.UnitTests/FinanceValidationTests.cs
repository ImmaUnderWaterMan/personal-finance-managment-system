using System.Globalization;
using PersonalFinance.Contracts.Accounts;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Contracts.Validation;
using PersonalFinance.TransactionModule;
using Xunit;

namespace PersonalFinance.UnitTests;

public sealed class FinanceValidationTests
{
    [Theory]
    [InlineData("0.01", true, true)]
    [InlineData("999999999.01", true, true)]
    [InlineData("9999999999999999.99", true, true)]
    [InlineData("-9999999999999999.99", false, true)]
    [InlineData("0", false, true)]
    [InlineData("1.001", false, false)]
    [InlineData("0.001", false, false)]
    [InlineData("10000000000000000", false, false)]
    [InlineData("-10000000000000000", false, false)]
    [InlineData("79228162514264337593543950335", false, false)]
    [InlineData("-79228162514264337593543950335", false, false)]
    public void Money_boundaries_match_the_documented_rules(string text, bool positive, bool openingBalance)
    {
        var amount = decimal.Parse(text, CultureInfo.InvariantCulture);
        Assert.Equal(positive, FinanceValidation.IsValidPositiveAmount(amount));
        Assert.Equal(openingBalance, FinanceValidation.IsValidOpeningBalance(amount));
    }

    [Theory]
    [InlineData("1 234,56", "1234.56")]
    [InlineData("1\u00a0234,56", "1234.56")]
    [InlineData("1\u202f234.56", "1234.56")]
    [InlineData(" -0,01 ", "-0.01")]
    [InlineData("9999999999999999,99", "9999999999999999.99")]
    public void Money_input_supports_Russian_and_invariant_decimal_separators(string text, string expected)
    {
        Assert.True(FinanceValidation.TryParseMoney(text, out var amount));
        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), amount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1e2")]
    [InlineData("1,2.3")]
    [InlineData("79228162514264337593543950336")]
    public void Invalid_money_text_is_rejected_without_overflow(string text) =>
        Assert.False(FinanceValidation.TryParseMoney(text, out _));

    [Fact]
    public void Name_and_comment_limits_are_explicit()
    {
        Assert.True(FinanceValidation.IsValidName("  " + new string('Я', 100) + "  "));
        Assert.False(FinanceValidation.IsValidName(new string('Я', 101)));
        Assert.False(FinanceValidation.IsValidName(" \t "));
        Assert.False(FinanceValidation.IsValidName(null));
        Assert.True(FinanceValidation.IsValidComment(null));
        Assert.True(FinanceValidation.IsValidComment(new string('Я', 150)));
        Assert.False(FinanceValidation.IsValidComment(new string('Я', 151)));
    }

    [Theory]
    [InlineData("2026-12-30T20:59:59Z", "2026-12-30")]
    [InlineData("2026-12-30T21:00:00Z", "2026-12-31")]
    [InlineData("2026-12-31T21:00:00Z", "2027-01-01")]
    public void Business_date_follows_Moscow_midnight_instead_of_the_host_time_zone(string utc, string date)
    {
        var clock = new Clock(DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture));
        Assert.Equal(DateOnly.Parse(date, CultureInfo.InvariantCulture), FinanceValidation.Today(clock));
    }

    [Fact]
    public async Task Future_date_becomes_valid_at_Moscow_midnight_without_restarting_the_service()
    {
        var clock = new Clock(new(2026, 12, 30, 20, 59, 59, TimeSpan.Zero));
        var repository = new InMemoryTransactionRepository();
        var service = new TransactionService(repository, new AvailableAccount(), clock);
        var user = Guid.NewGuid();
        var category = await service.CreateCategoryAsync(user, new("Продукты", TransactionType.Expense));
        var request = new CreateTransactionRequest(Guid.NewGuid(), Guid.NewGuid(), category.Id,
            TransactionType.Expense, 0.01m, new(2026, 12, 31), null);

        var error = await Assert.ThrowsAsync<TransactionException>(() => service.RegisterAsync(user, request));
        Assert.Equal(TransactionErrorCodes.InvalidOperationDate, error.Code);
        Assert.Null(await repository.FindByRequestIdAsync(user, request.RequestId));
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        Assert.Equal(request.OperationDate, (await service.RegisterAsync(user, request)).OperationDate);
    }

    [Fact]
    public async Task Exact_replay_of_a_legacy_operation_is_preserved_but_a_new_old_date_is_rejected()
    {
        var user = Guid.NewGuid();
        var repository = new InMemoryTransactionRepository();
        var service = new TransactionService(repository, new AvailableAccount(), new Clock(new(2026, 12, 31, 9, 0, 0, TimeSpan.Zero)));
        var request = new CreateTransactionRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            TransactionType.Expense, 100, new(1899, 12, 31), null);
        var original = await repository.AddOrGetAsync(new(Guid.NewGuid(), user, request));

        Assert.Equal(original.Id, (await service.RegisterAsync(user, request)).Id);
        var error = await Assert.ThrowsAsync<TransactionException>(() => service.RegisterAsync(user, request with { RequestId = Guid.NewGuid() }));
        Assert.Equal(TransactionErrorCodes.InvalidOperationDate, error.Code);
    }

    private sealed class Clock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class AvailableAccount : IAccountValidationService
    {
        public Task<ValidationResult> ValidateAsync(AccountCheckRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ValidationResult(true, null));
    }
}
