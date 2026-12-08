using PersonalFinance.Contracts.Transactions;

namespace PersonalFinance.TransactionModule;

public interface ITransactionRepository
{
    Task AddCategoryAsync(Category category, CancellationToken cancellationToken = default);
    Task<Category?> GetCategoryAsync(Guid userId, Guid categoryId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Category>> GetCategoriesAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<FinancialTransaction?> FindByRequestIdAsync(Guid userId, Guid requestId, CancellationToken cancellationToken = default);
    Task<FinancialTransaction> AddOrGetAsync(FinancialTransaction transaction, CancellationToken cancellationToken = default);
    Task<TransactionHistoryPage> GetHistoryAsync(Guid userId, TransactionHistoryRequest request, CancellationToken cancellationToken = default);
    Task<TransactionReportDataDto> GetReportDataAsync(Guid userId, DateOnly from, DateOnly toExclusive, CancellationToken cancellationToken = default);
    Task<decimal> GetExpenseTotalAsync(ExpenseSummaryRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CategoryTotalDto>> GetExpenseTotalsAsync(Guid userId, DateOnly from, DateOnly toExclusive, CancellationToken cancellationToken = default);
}
