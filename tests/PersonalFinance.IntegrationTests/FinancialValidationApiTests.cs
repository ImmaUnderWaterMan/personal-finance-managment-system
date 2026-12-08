using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PersonalFinance.Contracts.Accounts;
using PersonalFinance.Contracts.Budgets;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Contracts.Validation;
using Xunit;

namespace PersonalFinance.IntegrationTests;

public sealed class FinancialValidationApiTests : IAsyncLifetime
{
    private readonly FinanceApiFactory factory = new();
    private readonly Guid owner = Guid.NewGuid();
    private readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private HttpClient client = null!;
    private Guid accountId;
    private Guid categoryId;
    private string BudgetPath => $"/api/v1/budgets/{categoryId}/2026/12";

    public async Task InitializeAsync()
    {
        client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthenticationHandler.UserHeader, owner.ToString());
        using var scope = factory.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountService>();
        var transactions = scope.ServiceProvider.GetRequiredService<ITransactionService>();
        accountId = (await accounts.CreateAsync(owner, new("Основной", 0))).Id;
        categoryId = (await transactions.CreateCategoryAsync(owner, new("Продукты", TransactionType.Expense))).Id;
        await scope.ServiceProvider.GetRequiredService<IBudgetService>().SetAsync(owner, new(categoryId, 2026, 12, 100));
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await factory.DisposeAsync();
    }

    [Theory]
    [InlineData("0.01")]
    [InlineData("999999999.01")]
    [InlineData("9999999999999999.99")]
    public async Task Transaction_and_budget_accept_the_same_positive_money_boundaries(string text)
    {
        var amount = decimal.Parse(text, CultureInfo.InvariantCulture);
        using var operation = await client.PostAsJsonAsync("/api/v1/transactions", Request() with { Amount = amount }, json);
        operation.EnsureSuccessStatusCode();
        Assert.Equal(amount, (await operation.Content.ReadFromJsonAsync<TransactionDto>(json))!.Amount);
        using var budget = await client.PutAsJsonAsync(BudgetPath, new SetBudgetRequest(categoryId, 2026, 12, amount), json);
        budget.EnsureSuccessStatusCode();
        Assert.Equal(amount, (await budget.Content.ReadFromJsonAsync<BudgetDto>(json))!.Limit);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0.01")]
    [InlineData("0.001")]
    [InlineData("1.001")]
    [InlineData("10000000000000000")]
    [InlineData("79228162514264337593543950335")]
    [InlineData("-79228162514264337593543950335")]
    public async Task Invalid_amounts_are_rejected_by_the_server_without_saving_or_overwriting(string text)
    {
        var amount = decimal.Parse(text, CultureInfo.InvariantCulture);
        using var operation = await client.PostAsJsonAsync("/api/v1/transactions", Request() with { Amount = amount }, json);
        await AssertProblem(operation, TransactionErrorCodes.InvalidAmount);
        Assert.Empty(await History());
        using var budget = await client.PutAsJsonAsync(BudgetPath, new SetBudgetRequest(categoryId, 2026, 12, amount), json);
        await AssertProblem(budget, BudgetErrorCodes.InvalidLimit);
        var saved = await client.GetFromJsonAsync<BudgetSummaryDto>(BudgetPath, json);
        Assert.Equal(100m, saved!.Limit);
    }

    [Theory]
    [InlineData("1900-01-01")]
    [InlineData("2024-02-29")]
    [InlineData("2026-12-31")]
    public async Task Operation_date_boundaries_are_accepted(string date)
    {
        var request = Request() with { OperationDate = DateOnly.Parse(date, CultureInfo.InvariantCulture) };
        using var response = await client.PostAsJsonAsync("/api/v1/transactions", request, json);
        response.EnsureSuccessStatusCode();
        Assert.Equal(request.OperationDate, Assert.Single(await History()).OperationDate);
    }

    [Theory]
    [InlineData("0001-01-01")]
    [InlineData("1899-12-31")]
    [InlineData("2027-01-01")]
    [InlineData("9999-12-31")]
    public async Task Invalid_dates_cannot_be_submitted_directly_to_the_API(string date)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/transactions",
            Request() with { OperationDate = DateOnly.Parse(date, CultureInfo.InvariantCulture) }, json);
        await AssertProblem(response, TransactionErrorCodes.InvalidOperationDate);
        Assert.Empty(await History());
    }

    [Fact]
    public async Task Missing_operation_date_is_not_treated_as_a_valid_default()
    {
        var request = Request();
        using var response = await client.PostAsJsonAsync("/api/v1/transactions", new
        {
            request.RequestId,
            request.AccountId,
            request.CategoryId,
            request.Type,
            request.Amount
        }, json);
        await AssertProblem(response, TransactionErrorCodes.InvalidOperationDate);
        Assert.Empty(await History());
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public async Task Category_name_uses_the_same_trimmed_length_limit_as_accounts(int length, bool valid)
    {
        var name = "  " + new string('Я', length) + "  ";
        using var category = await client.PostAsJsonAsync("/api/v1/categories", new CreateCategoryRequest(name, TransactionType.Expense), json);
        using var account = await client.PostAsJsonAsync("/api/v1/accounts", new CreateAccountRequest(name, 0), json);
        if (valid)
        {
            category.EnsureSuccessStatusCode();
            account.EnsureSuccessStatusCode();
            Assert.Equal(name.Trim(), (await category.Content.ReadFromJsonAsync<CategoryDto>(json))!.Name);
            Assert.Equal(name.Trim(), (await account.Content.ReadFromJsonAsync<AccountDto>(json))!.Name);
        }
        else
        {
            await AssertProblem(category, TransactionErrorCodes.InvalidName);
            await AssertProblem(account, AccountErrorCodes.InvalidName);
        }
    }

    [Theory]
    [InlineData(150, true)]
    [InlineData(151, false)]
    public async Task Comment_limit_is_enforced_by_the_server(int length, bool valid)
    {
        var request = Request() with { Comment = new string('Я', length) };
        using var response = await client.PostAsJsonAsync("/api/v1/transactions", request, json);
        if (valid)
        {
            response.EnsureSuccessStatusCode();
            Assert.Equal(request.Comment, Assert.Single(await History()).Comment);
        }
        else
        {
            await AssertProblem(response, TransactionErrorCodes.InvalidComment);
            Assert.Empty(await History());
        }
    }

    private CreateTransactionRequest Request() =>
        new(Guid.NewGuid(), accountId, categoryId, TransactionType.Expense, 100, FinanceApiFactory.Today, null);

    private async Task<IReadOnlyList<TransactionDto>> History() =>
        (await client.GetFromJsonAsync<TransactionPageDto>("/api/v1/transactions?from=1900-01-01&toExclusive=2027-01-01", json))!.Items;

    private static async Task AssertProblem(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("title").GetString()));
    }
}
