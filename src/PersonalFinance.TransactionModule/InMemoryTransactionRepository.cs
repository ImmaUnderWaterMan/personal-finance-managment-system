using PersonalFinance.Contracts.Accounts;
using PersonalFinance.Contracts.Transactions;

namespace PersonalFinance.TransactionModule;

public sealed class InMemoryTransactionRepository(IAccountService? accounts = null) : ITransactionRepository
{
    private readonly Dictionary<Guid, Category> categories = [];
    private readonly Dictionary<(Guid UserId, Guid RequestId), FinancialTransaction> transactions = [];
    private readonly object syncRoot = new();

    public Task AddCategoryAsync(Category category, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (syncRoot)
        {
            categories.Add(category.Id, category);
        }

        return Task.CompletedTask;
    }

    public Task<Category?> GetCategoryAsync(Guid userId, Guid categoryId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (syncRoot)
        {
            return Task.FromResult(categories.TryGetValue(categoryId, out var category) && category.UserId == userId
                ? category
                : null);
        }
    }

    public Task<IReadOnlyList<Category>> GetCategoriesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (syncRoot)
        {
            return Task.FromResult<IReadOnlyList<Category>>(categories.Values
                .Where(category => category.UserId == userId)
                .OrderBy(category => category.Name, StringComparer.Ordinal)
                .ToArray());
        }
    }

    public Task<FinancialTransaction?> FindByRequestIdAsync(Guid userId, Guid requestId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (syncRoot)
        {
            return Task.FromResult(transactions.GetValueOrDefault((userId, requestId)));
        }
    }

    public Task<FinancialTransaction> AddOrGetAsync(FinancialTransaction transaction, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (syncRoot)
        {
            var key = (transaction.UserId, transaction.Request.RequestId);
            if (transactions.TryGetValue(key, out var existing))
            {
                return Task.FromResult(existing);
            }

            transactions.Add(key, transaction);
            return Task.FromResult(transaction);
        }
    }

    public async Task<TransactionHistoryPage> GetHistoryAsync(
        Guid userId, TransactionHistoryRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var search = request.Search ?? "";
        var accountNames = accounts is not null && search.Length > 0
            ? (await accounts.GetAllAsync(userId, cancellationToken)).ToDictionary(a => a.Id, a => a.Name)
            : new Dictionary<Guid, string>();
        lock (syncRoot)
        {
            var matches = transactions.Values.Where(t => t.UserId == userId &&
                (!request.From.HasValue || t.Request.OperationDate >= request.From.Value) &&
                (!request.ToExclusive.HasValue || t.Request.OperationDate < request.ToExclusive.Value) &&
                (search.Length == 0 || (t.Request.Comment ?? "").Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    categories[t.Request.CategoryId].Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    accountNames.GetValueOrDefault(t.Request.AccountId, "").Contains(search, StringComparison.OrdinalIgnoreCase)));
            var total = matches.Count();
            var items = matches.OrderByDescending(t => t.Request.OperationDate).ThenBy(t => t.Id)
                .Skip((request.Page - 1) * request.PageSize).Take(request.PageSize).ToArray();
            return new(items, total);
        }
    }

    public Task<TransactionReportDataDto> GetReportDataAsync(
        Guid userId, DateOnly from, DateOnly toExclusive, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (syncRoot)
        {
            var history = transactions.Values.Where(t => t.UserId == userId && t.Request.OperationDate < toExclusive);
            var byAccount = history.GroupBy(t => t.Request.AccountId).Select(g => new AccountActivityDto(g.Key,
                g.Where(t => t.Request.OperationDate < from).Sum(t => t.Request.Type == TransactionType.Income ? t.Request.Amount : -t.Request.Amount),
                g.Where(t => t.Request.OperationDate >= from && t.Request.Type == TransactionType.Income).Sum(t => t.Request.Amount),
                g.Where(t => t.Request.OperationDate >= from && t.Request.Type == TransactionType.Expense).Sum(t => t.Request.Amount))).ToArray();
            var byCategory = history.Where(t => t.Request.OperationDate >= from && t.Request.Type == TransactionType.Expense)
                .GroupBy(t => t.Request.CategoryId).Select(g => new CategoryTotalDto(g.Key, g.Sum(t => t.Request.Amount))).ToArray();
            return Task.FromResult(new TransactionReportDataDto(byAccount, byCategory));
        }
    }

    public Task<decimal> GetExpenseTotalAsync(ExpenseSummaryRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (syncRoot)
        {
            return Task.FromResult(transactions.Values.Where(t => t.UserId == request.UserId &&
                t.Request.CategoryId == request.CategoryId && t.Request.Type == TransactionType.Expense &&
                t.Request.OperationDate >= request.From && t.Request.OperationDate < request.ToExclusive).Sum(t => t.Request.Amount));
        }
    }

    public Task<IReadOnlyList<CategoryTotalDto>> GetExpenseTotalsAsync(
        Guid userId, DateOnly from, DateOnly toExclusive, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (syncRoot)
        {
            return Task.FromResult<IReadOnlyList<CategoryTotalDto>>(transactions.Values
                .Where(t => t.UserId == userId && t.Request.Type == TransactionType.Expense &&
                    t.Request.OperationDate >= from && t.Request.OperationDate < toExclusive)
                .GroupBy(t => t.Request.CategoryId).Select(g => new CategoryTotalDto(g.Key, g.Sum(t => t.Request.Amount)))
                .ToArray());
        }
    }

}
