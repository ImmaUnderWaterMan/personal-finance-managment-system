using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using PersonalFinance.Contracts.Auth;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Contracts.Validation;
using PersonalFinance.Wpf;
using Xunit;

namespace PersonalFinance.UnitTests;

public sealed class ClientReliabilityTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    [Theory]
    [InlineData(401, "Сессия истекла")]
    [InlineData(429, "Слишком много попыток")]
    [InlineData(503, "временно недоступен")]
    [InlineData(502, "временно недоступен")]
    public async Task HTTP_failures_have_readable_messages_without_exposing_raw_pages(int status, string message)
    {
        using var api = Api((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        { Content = new StringContent("<html>internal proxy details</html>") }));
        var error = await Assert.ThrowsAsync<FinanceApiException>(() => api.GetAsync<object>("accounts"));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Contains(message, error.Message);
        Assert.DoesNotContain("internal proxy", error.Message);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    public async Task Invalid_successful_response_is_a_handled_client_error(string body)
    {
        using var api = Api((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }));
        var error = await Assert.ThrowsAsync<FinanceApiException>(() => api.GetAsync<object>("accounts"));
        Assert.Equal("INVALID_API_RESPONSE", error.Code);
    }

    [Fact]
    public async Task Timeout_is_localized_and_caller_cancellation_is_propagated()
    {
        using var timeoutApi = Api((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("technical timeout")));
        var timeout = await Assert.ThrowsAsync<FinanceApiException>(() => timeoutApi.GetAsync<object>("accounts"));
        Assert.Equal("API_TIMEOUT", timeout.Code);
        Assert.Contains("не ответил вовремя", timeout.Message);
        using var cancelledApi = Api(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return Json(new { }); });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledApi.GetAsync<object>("accounts", cancellation.Token));
    }

    [Fact]
    public async Task Validation_problem_and_retry_after_are_understandable()
    {
        using var invalid = Api((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        { Content = JsonContent.Create(new { title = "technical binding error", errors = new { amount = new[] { "JSON conversion failed" } } }) }));
        var validation = await Assert.ThrowsAsync<FinanceApiException>(() => invalid.GetAsync<object>("accounts"));
        Assert.Equal("Проверьте правильность заполнения полей.", validation.Message);
        using var limited = Api((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("") };
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
            return Task.FromResult(response);
        });
        var rate = await Assert.ThrowsAsync<FinanceApiException>(() => limited.SendAsync<UserDto>("auth/login", new AuthRequest("x", "x")));
        Assert.Contains("30 с", rate.Message);
        Assert.False(rate.IsSessionExpired);
    }

    [Fact]
    public async Task Bad_login_does_not_raise_session_expiration()
    {
        using var api = Api((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        { Content = JsonContent.Create(new { title = "Неверный email или пароль." }) }));
        var events = 0;
        api.SessionExpired += (_, _) => events++;
        var error = await Assert.ThrowsAsync<FinanceApiException>(() => api.SendAsync<UserDto>("auth/login", new AuthRequest("x", "x")));
        Assert.False(error.IsSessionExpired);
        Assert.Equal(0, events);
    }

    [Fact]
    public async Task Network_failure_freezes_payload_reuses_id_and_completed_retry_sends_nothing()
    {
        var calls = 0;
        var requestIds = new List<Guid>();
        var savedId = Guid.NewGuid();
        using var api = Api(async (request, token) =>
        {
            var body = (await request.Content!.ReadFromJsonAsync<CreateTransactionRequest>(JsonOptions, token))!;
            calls++;
            requestIds.Add(body.RequestId);
            if (calls == 1) throw new HttpRequestException("connection lost");
            return Json(new TransactionDto(savedId, body.AccountId, body.CategoryId, body.Type, body.Amount, body.OperationDate, body.Comment));
        });
        var submission = new TransactionSubmission(api);
        var candidate = Candidate();
        await Assert.ThrowsAsync<FinanceApiException>(() => submission.SubmitAsync(candidate));
        Assert.True(submission.HasUncertainOutcome);
        var pendingId = submission.PendingRequest!.RequestId;
        Assert.NotEqual(Guid.Empty, pendingId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => submission.SubmitAsync(candidate with { Amount = 200 }));
        Assert.Equal(1, calls);
        var saved = await submission.SubmitAsync(candidate);
        Assert.Equal(savedId, saved.Id);
        Assert.Equal(new[] { pendingId, pendingId }, requestIds);
        Assert.False(submission.HasUncertainOutcome);
        Assert.Equal(saved, await submission.SubmitAsync(candidate));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Definite_rejection_allows_editing_and_assigns_a_new_request_id()
    {
        var ids = new List<Guid>();
        using var api = Api(async (request, token) =>
        {
            var body = (await request.Content!.ReadFromJsonAsync<CreateTransactionRequest>(JsonOptions, token))!;
            ids.Add(body.RequestId);
            if (ids.Count == 1) return new(HttpStatusCode.BadRequest)
            { Content = JsonContent.Create(new { title = "Проверьте сумму.", code = "INVALID_AMOUNT" }) };
            return Json(new TransactionDto(Guid.NewGuid(), body.AccountId, body.CategoryId, body.Type, body.Amount, body.OperationDate, body.Comment));
        });
        var submission = new TransactionSubmission(api);
        await Assert.ThrowsAsync<FinanceApiException>(() => submission.SubmitAsync(Candidate()));
        Assert.False(submission.HasUncertainOutcome);
        Assert.Null(submission.PendingRequest);
        var candidate = Candidate();
        await submission.SubmitAsync(candidate with { Amount = 50 });
        Assert.NotEqual(ids[0], ids[1]);
    }

    [Fact]
    public async Task Session_loss_during_retry_preserves_original_request_and_requires_the_original_user()
    {
        var firstUser = Guid.NewGuid();
        var secondUser = Guid.NewGuid();
        var nextUser = firstUser;
        var posts = 0;
        var expiredEvents = 0;
        using var api = Api((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("auth/login", StringComparison.Ordinal))
                return Task.FromResult(Json(new UserDto(nextUser, "Тест", "test@example.invalid")));
            posts++;
            if (posts == 1) throw new HttpRequestException("lost response");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        });
        api.SessionExpired += (_, _) => expiredEvents++;
        await api.SendAsync<UserDto>("auth/login", new AuthRequest("x", "x"));
        var submission = new TransactionSubmission(api);
        var candidate = Candidate();
        await Assert.ThrowsAsync<FinanceApiException>(() => submission.SubmitAsync(candidate));
        var original = submission.PendingRequest;
        var expired = await Assert.ThrowsAsync<FinanceApiException>(() => submission.SubmitAsync(candidate));
        Assert.True(expired.IsSessionExpired);
        Assert.True(submission.HasUncertainOutcome);
        Assert.Equal(original, submission.PendingRequest);
        Assert.Equal(1, expiredEvents);
        nextUser = secondUser;
        await api.SendAsync<UserDto>("auth/login", new AuthRequest("x", "x"));
        Assert.True(submission.RequiresOriginalUser);
        await Assert.ThrowsAsync<InvalidOperationException>(() => submission.SubmitAsync(candidate));
        Assert.Equal(2, posts);
    }

    [Theory]
    [InlineData("79228162514264337593543950335", "0.01")]
    [InlineData("-79228162514264337593543950335", "0.01")]
    [InlineData("0", "0")]
    [InlineData("100", "100")]
    public void Percentage_handles_extreme_decimal_values_without_overflow(string part, string total)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var result = FinanceMath.Percentage(decimal.Parse(part, culture), decimal.Parse(total, culture));
        Assert.True(double.IsFinite(result));
        if (total == "0") Assert.Equal(0d, result);
        if (part == total && total != "0") Assert.Equal(100d, result);
    }

    private static CreateTransactionRequest Candidate() =>
        new(Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), TransactionType.Expense, 100, new(2026, 11, 1), "Тест");

    private static HttpResponseMessage Json<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private static FinanceApi Api(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new HttpClient(new CallbackHandler(send)) { BaseAddress = new Uri("http://localhost/api/v1/") });

    private sealed class CallbackHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
