using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace PersonalFinance.Contracts.Validation;

public static class FinanceValidation
{
    public const decimal MaxAmount = 9999999999999999.99m;
    public const int MaxNameLength = 100;
    public const int MaxCommentLength = 150;
    public static readonly DateOnly MinOperationDate = new(1900, 1, 1);
    private static readonly TimeZoneInfo BusinessTimeZone =
        TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Moscow", out var zone)
            ? zone : TimeZoneInfo.FindSystemTimeZoneById("Russian Standard Time");

    public const string AmountError = "Укажите сумму от 0,01 до 9 999 999 999 999 999,99 ₽ с точностью до копеек.";
    public const string OpeningBalanceError = "Начальный остаток должен быть в пределах ±9 999 999 999 999 999,99 ₽ с точностью до копеек.";
    public const string NameError = "Название должно содержать от 1 до 100 символов после удаления крайних пробелов.";
    public const string CommentError = "Комментарий должен содержать не более 150 символов.";
    public const string OperationDateError = "Выберите дату от 01.01.1900 до сегодняшнего дня по московскому времени.";

    public static bool IsValidOpeningBalance(decimal amount) =>
        amount >= -MaxAmount && amount <= MaxAmount && decimal.Round(amount, 2) == amount;

    public static bool IsValidPositiveAmount(decimal amount) =>
        amount > 0 && IsValidOpeningBalance(amount);

    public static bool IsValidName([NotNullWhen(true)] string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= MaxNameLength;

    public static bool IsValidComment(string? comment) => comment is null || comment.Length <= MaxCommentLength;

    public static DateOnly Today(TimeProvider? timeProvider = null) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime((timeProvider ?? TimeProvider.System).GetUtcNow(), BusinessTimeZone).DateTime);

    public static bool IsValidOperationDate(DateOnly date, DateOnly today) => date >= MinOperationDate && date <= today;

    public static bool TryParseMoney(string value, out decimal amount)
    {
        var raw = value.Trim().Replace(" ", "").Replace("\u00a0", "").Replace("\u202f", "").Replace(',', '.');
        return decimal.TryParse(raw, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out amount);
    }
}
