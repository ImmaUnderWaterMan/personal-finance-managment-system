using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace PersonalFinance.Api;

public sealed class AuthenticationLimits
{
    public int LoginPermitLimit { get; set; } = 10;
    public int LoginWindowSeconds { get; set; } = 60;
    public int RegistrationPermitLimit { get; set; } = 5;
    public int RegistrationWindowSeconds { get; set; } = 300;
}

public static class AuthenticationRateLimiting
{
    public const string LoginPolicy = "auth-login";
    public const string RegistrationPolicy = "auth-registration";

    public static IServiceCollection AddAuthenticationRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AuthenticationLimits>().Bind(configuration.GetSection("AuthenticationLimits"))
            .Validate(limits => limits.LoginPermitLimit is > 0 and <= 100000 && limits.RegistrationPermitLimit is > 0 and <= 100000 &&
                limits.LoginWindowSeconds is > 0 and <= 86400 && limits.RegistrationWindowSeconds is > 0 and <= 86400,
                "Укажите положительные лимиты запросов и окна от 1 до 86400 секунд.")
            .ValidateOnStart();
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (rejection, _) =>
            {
                var seconds = rejection.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry)
                    ? Math.Max(1L, (long)Math.Ceiling(retry.TotalSeconds)) : 1L;
                rejection.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                await Results.Problem(statusCode: 429,
                    title: $"Слишком много попыток. Повторите запрос через {seconds} с.",
                    extensions: new Dictionary<string, object?> { ["code"] = "AUTH_RATE_LIMITED" })
                    .ExecuteAsync(rejection.HttpContext);
            };
        });
        services.AddOptions<RateLimiterOptions>().Configure<IOptions<AuthenticationLimits>>((options, configured) =>
        {
            var limits = configured.Value;
            options.AddPolicy(LoginPolicy, context => RateLimitPartition.GetFixedWindowLimiter(ClientKey(context), _ =>
                Window(limits.LoginPermitLimit, limits.LoginWindowSeconds)));
            options.AddPolicy(RegistrationPolicy, context => RateLimitPartition.GetFixedWindowLimiter(ClientKey(context), _ =>
                Window(limits.RegistrationPermitLimit, limits.RegistrationWindowSeconds)));
        });
        return services;
    }

    private static FixedWindowRateLimiterOptions Window(int limit, int seconds) =>
        new() { PermitLimit = limit, Window = TimeSpan.FromSeconds(seconds), QueueLimit = 0, AutoReplenishment = true };

    private static string ClientKey(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        return address is null ? "unknown" : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }
}
