using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PersonalFinance.Contracts.Accounts;
using PersonalFinance.Contracts.Transactions;
using Xunit;

namespace PersonalFinance.IntegrationTests;

public sealed class HistoryPaginationApiTests : IAsyncLifetime
{
    private readonly FinanceApiFactory factory = new();
    private readonly Guid owner = Guid.NewGuid();
    private readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private HttpClient client = null!;
    private Guid markerId;

    public async Task InitializeAsync()
    {
        client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthenticationHandler.UserHeader, owner.ToString());
        using var scope = factory.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountService>();
        var transactions = scope.ServiceProvider.GetRequiredService<ITransactionService>();
        var account = await accounts.CreateAsync(owner, new("Основной счёт", 100));
        var category = await transactions.CreateCategoryAsync(owner, new("Продукты", TransactionType.Expense));
        for (var i = 0; i < 80; i++)
        {
            var saved = await transactions.RegisterAsync(owner, new(Guid.NewGuid(), account.Id, category.Id,
                TransactionType.Expense, 0.01m, new(2026, 11, i < 40 ? 1 : 20), i == 73 ? "Маркер 100%_" : "Операция"));
            if (i == 73) markerId = saved.Id;
        }
        var stranger = Guid.NewGuid();
        var foreignAccount = await accounts.CreateAsync(stranger, new("Основной счёт", 0));
        var foreignCategory = await transactions.CreateCategoryAsync(stranger, new("Продукты", TransactionType.Expense));
        await transactions.RegisterAsync(stranger, new(Guid.NewGuid(), foreignAccount.Id, foreignCategory.Id,
            TransactionType.Expense, 999, new(2026, 11, 20), "Маркер 100%_"));
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await factory.DisposeAsync();
    }

    [Fact]
    public async Task Default_history_is_bounded_and_all_pages_are_stable_without_duplicates()
    {
        var first = await Page();
        Assert.Equal(1, first.Page);
        Assert.Equal(25, first.PageSize);
        Assert.Equal(80, first.TotalCount);
        Assert.Equal(4, first.TotalPages);
        Assert.Equal(25, first.Items.Count);
        var all = new List<TransactionDto>(first.Items);
        for (var number = 2; number <= first.TotalPages; number++)
            all.AddRange((await Page($"page={number}")).Items);
        Assert.Equal(80, all.Count);
        Assert.Equal(80, all.Select(t => t.Id).Distinct().Count());
        Assert.Equal(all.OrderByDescending(t => t.OperationDate).ThenBy(t => t.Id).Select(t => t.Id), all.Select(t => t.Id));
        Assert.Equal(first.Items.Select(t => t.Id), (await Page()).Items.Select(t => t.Id));
        var missing = await Page("page=5");
        Assert.Empty(missing.Items);
        Assert.Equal(80, missing.TotalCount);
    }

    [Theory]
    [InlineData("маркер", 1)]
    [InlineData("100%_", 1)]
    [InlineData("ПРОДУКТЫ", 80)]
    [InlineData("основной", 80)]
    [InlineData("нет совпадений", 0)]
    public async Task Search_covers_the_entire_owner_history_and_returns_filtered_totals(string term, int count)
    {
        await Page("page=3");
        var result = await Page("search=" + Uri.EscapeDataString(term));
        Assert.Equal(count, result.TotalCount);
        Assert.Equal(1, result.Page);
        Assert.InRange(result.Items.Count, 0, 25);
        if (count == 1) Assert.Equal(markerId, Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Date_filters_and_search_are_applied_before_pagination()
    {
        const string period = "from=2026-11-01&toExclusive=2026-11-20";
        var first = await Page(period);
        var second = await Page(period + "&page=2");
        Assert.Equal(40, first.TotalCount);
        Assert.Equal(25, first.Items.Count);
        Assert.Equal(15, second.Items.Count);
        Assert.All(first.Items.Concat(second.Items), t => Assert.Equal(new DateOnly(2026, 11, 1), t.OperationDate));
        Assert.Empty((await Page(period + "&search=" + Uri.EscapeDataString("маркер"))).Items);
        var marker = await Page("from=2026-11-20&toExclusive=2026-11-21&search=" + Uri.EscapeDataString("маркер"));
        Assert.Equal(markerId, Assert.Single(marker.Items).Id);
    }

    [Theory]
    [InlineData("page=0", TransactionErrorCodes.InvalidPage)]
    [InlineData("page=-1", TransactionErrorCodes.InvalidPage)]
    [InlineData("page=2147483647&pageSize=100", TransactionErrorCodes.InvalidPage)]
    [InlineData("pageSize=0", TransactionErrorCodes.InvalidPage)]
    [InlineData("pageSize=101", TransactionErrorCodes.InvalidPage)]
    [InlineData("from=2026-11-20&toExclusive=2026-11-01", TransactionErrorCodes.InvalidPeriod)]
    public async Task Invalid_history_parameters_return_clear_bad_request(string query, string code)
    {
        using var response = await client.GetAsync("/api/v1/transactions?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Search_length_and_maximum_page_size_are_enforced()
    {
        using var response = await client.GetAsync("/api/v1/transactions?search=" + new string('a', 151));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(TransactionErrorCodes.InvalidSearch, body.RootElement.GetProperty("code").GetString());
        Assert.Equal(80, (await Page("pageSize=100")).Items.Count);
    }

    private async Task<TransactionPageDto> Page(string query = "") =>
        (await client.GetFromJsonAsync<TransactionPageDto>("/api/v1/transactions?" + query, json))!;
}
