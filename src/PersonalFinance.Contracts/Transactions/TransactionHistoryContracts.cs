namespace PersonalFinance.Contracts.Transactions;

public record TransactionHistoryRequest(
    DateOnly? From = null,
    DateOnly? ToExclusive = null,
    string? Search = null,
    int Page = 1,
    int PageSize = 25)
{
    public const int MaxPageSize = 100;
    public const int MaxSearchLength = 150;
}

public record TransactionPageDto(IReadOnlyList<TransactionDto> Items, int Page, int PageSize, int TotalCount)
{
    public int TotalPages => TotalCount == 0 ? 0 : 1 + (TotalCount - 1) / PageSize;
}

public record AccountActivityDto(Guid AccountId, decimal BalanceChangeBefore, decimal Income, decimal Expense);

public record CategoryTotalDto(Guid CategoryId, decimal Amount);

public record TransactionReportDataDto(IReadOnlyList<AccountActivityDto> Accounts, IReadOnlyList<CategoryTotalDto> Categories);
