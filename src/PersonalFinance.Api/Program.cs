using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PersonalFinance.AccountModule;
using PersonalFinance.Api;
using PersonalFinance.BudgetModule;
using PersonalFinance.Contracts.Accounts;
using PersonalFinance.Contracts.Budgets;
using PersonalFinance.Contracts.Reports;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Persistence;
using PersonalFinance.Persistence.Data;
using PersonalFinance.Persistence.Migrations;
using PersonalFinance.ReportModule;
using PersonalFinance.TransactionModule;

var migrateOnly = args.Contains("--migrate", StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(args.Where(arg => arg != "--migrate").ToArray());
builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("PERSONAL_FINANCE_API_URL") ?? "http://localhost:5080");
var connection = builder.Configuration.GetConnectionString("Finance")
    ?? Environment.GetEnvironmentVariable("PERSONAL_FINANCE_DB")
    ?? throw new InvalidOperationException("Не настроено подключение Finance. Задайте ConnectionStrings:Finance через User Secrets или PERSONAL_FINANCE_DB.");
if (migrateOnly)
{
    try
    {
        var result = await new DatabaseSchemaMigrator().UpdateAsync(connection);
        Console.WriteLine($"Схема БД: версия {result.CurrentVersion}; применено {result.AppliedCount}; принятие исходной схемы: {result.AdoptedLegacySchema}; создание БД: {result.CreatedDatabase}.");
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine(exception is SchemaMigrationException ? exception.Message :
            "Не удалось обновить схему БД. Проверьте подключение, права и состояние базы; незавершённые изменения откатываются.");
        Environment.ExitCode = 1;
    }
    return;
}
builder.Services.AddSingleton(TimeProvider.System);
var dataProtection = builder.Services.AddDataProtection();
var keyRingPath = builder.Configuration["DataProtection:KeyRingPath"];
if (!string.IsNullOrWhiteSpace(keyRingPath)) dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keyRingPath));
builder.Services.AddAuthenticationRateLimiting(builder.Configuration);
builder.Services.AddDbContext<FinanceDbContext>(options => options.UseNpgsql(connection));
builder.Services.AddScoped<IAccountRepository, PostgresAccountRepository>();
builder.Services.AddScoped<IAccountService, AccountService>();
builder.Services.AddScoped<IAccountValidationService>(sp => sp.GetRequiredService<IAccountService>());
builder.Services.AddScoped<ITransactionRepository, PostgresTransactionRepository>();
builder.Services.AddScoped<ITransactionService, TransactionService>();
builder.Services.AddScoped<IExpenseQueryService>(sp => sp.GetRequiredService<ITransactionService>());
builder.Services.AddScoped<IBudgetRepository, PostgresBudgetRepository>();
builder.Services.AddScoped<IBudgetService, BudgetService>();
builder.Services.AddScoped<ReportService>();
builder.Services.AddScoped<IReportService>(sp => new PostgresReportService(sp.GetRequiredService<ReportService>(), sp.GetRequiredService<FinanceDbContext>()));
builder.Services.AddScoped<IPasswordHasher<PersonalFinance.Persistence.Entities.User>, PasswordHasher<PersonalFinance.Persistence.Entities.User>>();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "PersonalFinance.Session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.Events.OnValidatePrincipal = async context =>
    {
        var id = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var database = context.HttpContext.RequestServices.GetRequiredService<FinanceDbContext>();
        if (!Guid.TryParse(id, out var userId) ||
            !await database.Users.AsNoTracking().AnyAsync(user => user.Id == userId && user.IsActive, context.HttpContext.RequestAborted))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    };
    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
});
builder.Services.AddAuthorization();
builder.Services.AddControllers().AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
    options.SwaggerDoc("v1", new Microsoft.OpenApi.OpenApiInfo { Title = "Personal Finance API", Version = "v1" }));
var app = builder.Build();
app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (Exception exception) when (exception is AccountException or TransactionException or BudgetException or ReportException)
    {
        var code = exception switch
        {
            AccountException e => e.Code,
            TransactionException e => e.Code,
            BudgetException e => e.Code,
            ReportException e => e.Code,
            _ => "INVALID_REQUEST"
        };
        var status = code is AccountErrorCodes.ValidationTimeout or TransactionErrorCodes.ExpenseQueryTimeout
            ? StatusCodes.Status504GatewayTimeout
            : code.EndsWith("NOT_FOUND") ? 404 : code is "REQUEST_CONFLICT" or "ACCOUNT_ARCHIVED" ? 409 : 400;
        await Results.Problem(statusCode: status, title: exception.Message, extensions: new Dictionary<string, object?> { ["code"] = code }).ExecuteAsync(context);
    }
    catch (Exception exception) when (exception is OverflowException or PostgresException { SqlState: "22003" } or
        DbUpdateException { InnerException: PostgresException { SqlState: "22003" } })
    {
        app.Logger.LogWarning("Переполнение финансового расчёта {Path}", context.Request.Path);
        await Results.Problem(statusCode: 422, title: "Суммы слишком велики для расчёта. Уменьшите значения или выберите другой период.",
            extensions: new Dictionary<string, object?> { ["code"] = "FINANCIAL_OVERFLOW" }).ExecuteAsync(context);
    }
    catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: "23505" })
    {
        await Results.Problem(statusCode: 409, title: "Запись с такими данными уже существует.").ExecuteAsync(context);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception exception)
    {
        app.Logger.LogError(exception, "Ошибка API {Path}", context.Request.Path);
        await Results.Problem(statusCode: 503, title: "Сервис временно недоступен. Повторите запрос позже.",
            extensions: new Dictionary<string, object?> { ["code"] = "SERVICE_UNAVAILABLE" }).ExecuteAsync(context);
    }
});
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options => options.SwaggerEndpoint("/swagger/v1/swagger.json", "Personal Finance API v1"));
}
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapGet("/health", async (FinanceDbContext database, CancellationToken cancellationToken) =>
    await database.Database.CanConnectAsync(cancellationToken)
        ? Results.Ok(new { status = "ok" })
        : Results.Problem(statusCode: 503, title: "Нет подключения к PostgreSQL."));
app.Run();

public partial class Program { }
