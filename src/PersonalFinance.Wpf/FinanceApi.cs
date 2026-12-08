using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using PersonalFinance.Contracts.Auth;

namespace PersonalFinance.Wpf;

public sealed class FinanceApiException(string message, HttpStatusCode? statusCode = null, string? code = null, bool sessionExpired = false)
    : InvalidOperationException(message)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public string? Code { get; } = code;
    public bool IsSessionExpired { get; } = sessionExpired;
}

public sealed class FinanceApi : IDisposable
{
    private readonly HttpClient client;
    private readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    public Guid? CurrentUserId { get; private set; }
    public bool IsSessionExpired { get; private set; }
    public event EventHandler? SessionExpired;
    public event EventHandler? AuthenticationRestored;

    public FinanceApi() : this(CreateClient()) { }

    public FinanceApi(HttpClient client)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        if (client.BaseAddress is null) throw new ArgumentException("Укажите адрес API.", nameof(client));
    }

    private static HttpClient CreateClient()
    {
        var address = Environment.GetEnvironmentVariable("PERSONAL_FINANCE_API_URL") ?? "http://localhost:5080";
        if (!Uri.TryCreate(address.TrimEnd('/') + "/api/v1/", UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Некорректный адрес сервера API.");
        return new(new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true })
        { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(20) };
    }

    public Task<T> GetAsync<T>(string path, CancellationToken cancellationToken = default) =>
        SendCore<T>(path, null, HttpMethod.Get, cancellationToken);

    public Task<T> SendAsync<T>(string path, object? data = null, HttpMethod? method = null, CancellationToken cancellationToken = default) =>
        SendCore<T>(path, data, method ?? HttpMethod.Post, cancellationToken);

    private async Task<T> SendCore<T>(string path, object? data, HttpMethod method, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path)
            { Content = data is null ? null : JsonContent.Create(data, options: json) };
            using var response = await client.SendAsync(request, cancellationToken);
            await EnsureSuccess(response, path, cancellationToken);
            var result = await response.Content.ReadFromJsonAsync<T>(json, cancellationToken);
            if (result is null) throw new FinanceApiException("Сервер вернул пустой ответ. Повторите запрос.", code: "INVALID_API_RESPONSE");
            if (result is UserDto user && path.StartsWith("auth/", StringComparison.OrdinalIgnoreCase))
            {
                CurrentUserId = user.Id;
                IsSessionExpired = false;
                AuthenticationRestored?.Invoke(this, EventArgs.Empty);
            }
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new FinanceApiException("Сервер не ответил вовремя. Повторите запрос.", code: "API_TIMEOUT"); }
        catch (JsonException)
        { throw new FinanceApiException("Не удалось прочитать ответ сервера. Повторите запрос.", code: "INVALID_API_RESPONSE"); }
        catch (HttpRequestException exception)
        { throw new HttpRequestException("Не удалось подключиться к серверу. Проверьте соединение и повторите запрос.", exception, exception.StatusCode); }
    }

    private async Task EnsureSuccess(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        string? title = null;
        string? code = null;
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (document.RootElement.TryGetProperty("title", out var text) && text.ValueKind == JsonValueKind.String) title = text.GetString();
                if (document.RootElement.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String) code = value.GetString();
                if (document.RootElement.TryGetProperty("errors", out _)) title = "Проверьте правильность заполнения полей.";
            }
        }
        catch (JsonException) { }
        var authenticationAttempt = path.StartsWith("auth/login", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("auth/register", StringComparison.OrdinalIgnoreCase);
        var expired = response.StatusCode == HttpStatusCode.Unauthorized && !authenticationAttempt;
        if (expired)
        {
            title = "Сессия истекла. Войдите в систему снова.";
            if (!IsSessionExpired) { IsSessionExpired = true; SessionExpired?.Invoke(this, EventArgs.Empty); }
        }
        title ??= response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Неверный email или пароль.",
            HttpStatusCode.TooManyRequests => response.Headers.RetryAfter?.Delta is TimeSpan retry
                ? $"Слишком много попыток. Повторите запрос через {Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds))} с."
                : "Слишком много попыток. Повторите запрос позже.",
            HttpStatusCode.RequestTimeout => "Сервер не ответил вовремя. Повторите запрос.",
            HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or HttpStatusCode.InternalServerError
                => "Сервис временно недоступен. Повторите запрос позже.",
            _ => "Не удалось выполнить запрос. Проверьте данные и повторите попытку."
        };
        throw new FinanceApiException(title, response.StatusCode, code, expired);
    }

    public void Dispose() => client.Dispose();
}
