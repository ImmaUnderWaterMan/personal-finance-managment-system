using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PersonalFinance.AccountModule;
using PersonalFinance.Api;
using PersonalFinance.Contracts.Accounts;
using PersonalFinance.Contracts.Auth;
using PersonalFinance.Contracts.Budgets;
using PersonalFinance.Contracts.Reports;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Contracts.Validation;
using PersonalFinance.Persistence.Data;
using PersonalFinance.Wpf;
using Xunit;

namespace PersonalFinance.IntegrationTests;

public sealed class ApiReliabilityTests(AuthDatabaseFixture database) : IClassFixture<AuthDatabaseFixture>
{
    private const string Password = "ReliabilityTest!42";
    private readonly Guid owner = Guid.NewGuid();

    [PostgresFact]
    public async Task Login_is_limited_and_forwarded_header_cannot_reset_the_bucket()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var email = $"limit-login-{Guid.NewGuid():N}@example.invalid";
        using var registration = await client.PostAsJsonAsync("auth/register", new RegisterRequest("Тест", email, Password));
        registration.EnsureSuccessStatusCode();
        for (var i = 0; i < 2; i++)
        {
            using var rejected = await client.PostAsJsonAsync("auth/login", new AuthRequest(email, "wrong-password"));
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        }
        using var message = new HttpRequestMessage(HttpMethod.Post, "auth/login")
        { Content = JsonContent.Create(new AuthRequest(email, Password)) };
        message.Headers.Add("X-Forwarded-For", "203.0.113.123");
        using var limited = await client.SendAsync(message);
        await AssertRateLimit(limited);
    }

    [PostgresFact]
    public async Task Registration_quota_prevents_extra_user_and_has_a_separate_login_bucket()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var prefix = $"limit-register-{Guid.NewGuid():N}";
        for (var i = 0; i < 2; i++)
        {
            using var response = await client.PostAsJsonAsync("auth/register", new RegisterRequest("Тест", $"{prefix}-{i}@example.invalid", Password));
            response.EnsureSuccessStatusCode();
        }
        var thirdEmail = $"{prefix}-2@example.invalid";
        using var third = await client.PostAsJsonAsync("auth/register", new RegisterRequest("Тест", thirdEmail, Password));
        await AssertRateLimit(third);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
        Assert.Equal(2, await context.Users.CountAsync(u => u.Email.StartsWith(prefix)));
        Assert.False(await context.Users.AnyAsync(u => u.Email == thirdEmail));
        using var login = await client.PostAsJsonAsync("auth/login", new AuthRequest($"{prefix}-0@example.invalid", Password));
        login.EnsureSuccessStatusCode();
    }

    [PostgresFact]
    public async Task Expired_cookie_returns_a_clear_error_and_explicit_login_restores_the_session()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        await using var factory = Factory(services => services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            options.TimeProvider = clock;
            options.ExpireTimeSpan = TimeSpan.FromMinutes(1);
            options.SlidingExpiration = false;
        }));
        using var client = Client(factory);
        using var api = new FinanceApi(client);
        var email = $"expiry-{Guid.NewGuid():N}@example.invalid";
        var user = await api.SendAsync<UserDto>("auth/register", new RegisterRequest("Тест", email, Password));
        Assert.Equal(user, await api.GetAsync<UserDto>("auth/me"));
        var expirationEvents = 0;
        api.SessionExpired += (_, _) => expirationEvents++;
        clock.UtcNow = clock.UtcNow.AddMinutes(2);
        var error = await Assert.ThrowsAsync<FinanceApiException>(() => api.GetAsync<UserDto>("auth/me"));
        Assert.True(error.IsSessionExpired);
        Assert.Contains("Войдите", error.Message);
        Assert.True(api.IsSessionExpired);
        await Assert.ThrowsAsync<FinanceApiException>(() => api.GetAsync<UserDto>("auth/me"));
        Assert.Equal(1, expirationEvents);
        Assert.Equal(user, await api.SendAsync<UserDto>("auth/login", new AuthRequest(email, Password)));
        Assert.False(api.IsSessionExpired);
        Assert.Equal(user, await api.GetAsync<UserDto>("auth/me"));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lost_connection_before_or_after_commit_preserves_one_operation(bool beforeSend)
    {
        await using var factory = Factory(TestAuthentication);
        var data = await Seed(factory);
        using var handler = new LostConnectionHandler(beforeSend, factory.Server.CreateHandler());
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/api/v1/") };
        client.DefaultRequestHeaders.Add(TestAuthenticationHandler.UserHeader, owner.ToString());
        using var api = new FinanceApi(client);
        var submission = new TransactionSubmission(api);
        var candidate = new CreateTransactionRequest(Guid.Empty, data.Account, data.Expense, TransactionType.Expense, 25, new(2026, 11, 1), "Тест");
        await Assert.ThrowsAsync<FinanceApiException>(() => submission.SubmitAsync(candidate));
        Assert.True(submission.HasUncertainOutcome);
        var original = submission.PendingRequest!;
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
        Assert.Equal(beforeSend ? 0 : 1, await context.Transactions.CountAsync(t => t.UserId == owner));
        await Assert.ThrowsAsync<InvalidOperationException>(() => submission.SubmitAsync(candidate with { Amount = 26 }));
        Assert.Equal(1, handler.Attempts);
        var saved = await submission.SubmitAsync(candidate);
        Assert.Equal(2, handler.Attempts);
        Assert.Equal(saved, await submission.SubmitAsync(candidate));
        Assert.Equal(2, handler.Attempts);
        var row = Assert.Single(await context.Transactions.AsNoTracking().Where(t => t.UserId == owner).ToArrayAsync());
        Assert.Equal(original.RequestId, row.RequestId);
        Assert.Equal(25m, row.Amount);
        var conflict = await Assert.ThrowsAsync<FinanceApiException>(() => api.SendAsync<TransactionDto>("transactions", original with { Amount = 26 }));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(TransactionErrorCodes.RequestConflict, conflict.Code);
        Assert.Equal(1, await context.Transactions.CountAsync(t => t.UserId == owner));
        var report = await api.GetAsync<FinanceReportDto>("reports/summary?from=2026-11-01&toExclusive=2026-12-01");
        Assert.Equal(75m, Assert.Single(report.Accounts).BalanceAtEnd);
    }

    [Fact]
    public async Task Unavailable_database_returns_a_handled_service_error()
    {
        await using var factory = new AuthApiFactory("Host=127.0.0.1;Port=1;Database=missing;Username=test;Password=test-only;Timeout=1;Pooling=false");
        using var client = Client(factory);
        using var api = new FinanceApi(client);
        var error = await Assert.ThrowsAsync<FinanceApiException>(() => api.SendAsync<UserDto>("auth/login", new AuthRequest("test@example.invalid", Password)));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal("SERVICE_UNAVAILABLE", error.Code);
        Assert.DoesNotContain("Password", error.Message);
        using var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
    }

    [Fact]
    public async Task Arithmetic_overflow_is_a_clear_422_without_a_partial_report()
    {
        await using var factory = new FinanceApiFactory();
        using var client = factory.CreateClient();
        client.BaseAddress = new Uri("http://localhost/api/v1/");
        client.DefaultRequestHeaders.Add(TestAuthenticationHandler.UserHeader, owner.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
            await repository.AddAsync(new(Guid.NewGuid(), owner, "Контроль 1", decimal.MaxValue, false));
            await repository.AddAsync(new(Guid.NewGuid(), owner, "Контроль 2", decimal.MaxValue, false));
        }
        using var api = new FinanceApi(client);
        var error = await Assert.ThrowsAsync<FinanceApiException>(() => api.GetAsync<FinanceReportDto>("reports/summary?from=2026-11-01&toExclusive=2026-12-01"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
        Assert.Equal("FINANCIAL_OVERFLOW", error.Code);
        Assert.Contains("слишком велики", error.Message);
        Assert.DoesNotContain("OverflowException", error.Message);
    }

    [PostgresFact]
    public async Task Maximum_numeric_18_2_values_roundtrip_and_budget_percent_is_finite()
    {
        await using var factory = Factory(TestAuthentication);
        var seed = await Seed(factory, FinanceValidation.MaxAmount);
        using var client = Client(factory);
        client.DefaultRequestHeaders.Add(TestAuthenticationHandler.UserHeader, owner.ToString());
        using var api = new FinanceApi(client);
        foreach (var type in new[] { TransactionType.Income, TransactionType.Expense })
            await api.SendAsync<TransactionDto>("transactions", new CreateTransactionRequest(Guid.NewGuid(), seed.Account,
                type == TransactionType.Income ? seed.Income : seed.Expense, type, FinanceValidation.MaxAmount, new(2026, 11, 1), null));
        await api.SendAsync<BudgetDto>($"budgets/{seed.Expense}/2026/11", new SetBudgetRequest(seed.Expense, 2026, 11, 0.01m), HttpMethod.Put);
        var report = await api.GetAsync<FinanceReportDto>("reports/summary?from=2026-11-01&toExclusive=2026-12-01");
        Assert.Equal(FinanceValidation.MaxAmount, report.TotalIncome);
        Assert.Equal(FinanceValidation.MaxAmount, report.TotalExpense);
        Assert.Equal(FinanceValidation.MaxAmount, Assert.Single(report.Accounts).BalanceAtEnd);
        var budget = Assert.Single(await api.GetAsync<BudgetReportDto[]>("budgets?year=2026&month=11")).Budget;
        Assert.Equal(BudgetStatus.Exceeded, budget.Status);
        Assert.Equal(0.01m - FinanceValidation.MaxAmount, budget.Remaining);
        Assert.True(double.IsFinite(FinanceMath.Percentage(budget.Spent, budget.Limit)));
    }

    private AuthApiFactory Factory(Action<IServiceCollection>? configure = null) => new(database.ConnectionString, services =>
    {
        services.PostConfigure<AuthenticationLimits>(limits =>
        {
            limits.LoginPermitLimit = limits.RegistrationPermitLimit = 2;
            limits.LoginWindowSeconds = limits.RegistrationWindowSeconds = 60;
        });
        configure?.Invoke(services);
    });

    private static HttpClient Client(AuthApiFactory factory)
    {
        var client = factory.CreateClient();
        client.BaseAddress = new Uri("http://localhost/api/v1/");
        return client;
    }

    private static void TestAuthentication(IServiceCollection services) => services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = TestAuthenticationHandler.SchemeName;
        options.DefaultChallengeScheme = TestAuthenticationHandler.SchemeName;
    }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.SchemeName, _ => { });

    private async Task<(Guid Account, Guid Expense, Guid Income)> Seed(AuthApiFactory factory, decimal opening = 100)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO public.users(id,email,display_name,password) VALUES ({owner},{$"reliability-{owner:N}@example.invalid"},{"Reliability test"},{"temporary-test-hash"})");
        var account = await scope.ServiceProvider.GetRequiredService<IAccountService>().CreateAsync(owner, new("Основной", opening));
        var transactions = scope.ServiceProvider.GetRequiredService<ITransactionService>();
        var expense = await transactions.CreateCategoryAsync(owner, new("Расходы", TransactionType.Expense));
        var income = await transactions.CreateCategoryAsync(owner, new("Доходы", TransactionType.Income));
        return (account.Id, expense.Id, income.Id);
    }

    private static async Task AssertRateLimit(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter?.Delta);
        Assert.InRange(response.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
        var body = (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>());
        Assert.Equal("AUTH_RATE_LIMITED", body.GetProperty("code").GetString());
        Assert.Contains("Повторите", body.GetProperty("title").GetString());
    }

    private sealed class LostConnectionHandler(bool beforeSend, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Attempts { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            if (Attempts == 1 && beforeSend) throw new HttpRequestException("synthetic disconnect before request");
            var response = await base.SendAsync(request, cancellationToken);
            if (Attempts == 1) { response.Dispose(); throw new HttpRequestException("synthetic lost response after commit"); }
            return response;
        }
    }
}
