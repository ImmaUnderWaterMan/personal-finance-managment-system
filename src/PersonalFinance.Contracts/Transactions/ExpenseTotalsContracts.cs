namespace PersonalFinance.Contracts.Transactions;

public record ExpenseTotalsRequest(Guid UserId, DateOnly From, DateOnly ToExclusive);

public record ExpenseTotalsResult(bool Success, IReadOnlyList<CategoryTotalDto>? Totals, string? ErrorCode);
