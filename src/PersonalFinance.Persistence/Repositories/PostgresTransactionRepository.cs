using Microsoft.EntityFrameworkCore;
using PersonalFinance.Contracts.Accounts;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Persistence.Data;
using PersonalFinance.TransactionModule;
using Category = PersonalFinance.TransactionModule.Category;

namespace PersonalFinance.Persistence;

public sealed class PostgresTransactionRepository(FinanceDbContext context) : ITransactionRepository
{
    public async Task AddCategoryAsync(Category category, CancellationToken cancellationToken = default)
    {
        await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.categories(id,user_id,name,type) VALUES ({category.Id},{category.UserId},{category.Name},{(int)category.Type})", cancellationToken);
    }

    public async Task<Category?> GetCategoryAsync(Guid userId, Guid categoryId, CancellationToken cancellationToken = default)
    {
        var entity = await context.Categories.AsNoTracking().SingleOrDefaultAsync(c => c.UserId == userId && c.Id == categoryId, cancellationToken);
        return entity is null ? null : new(entity.Id, entity.UserId, entity.Name, (TransactionType)entity.Type);
    }

    public async Task<IReadOnlyList<Category>> GetCategoriesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var entities = await context.Categories.AsNoTracking().Where(c => c.UserId == userId).OrderBy(c => c.Name).ToArrayAsync(cancellationToken);
        return entities.Select(c => new Category(c.Id, c.UserId, c.Name, (TransactionType)c.Type)).ToArray();
    }

    public async Task<FinancialTransaction?> FindByRequestIdAsync(Guid userId, Guid requestId, CancellationToken cancellationToken = default)
    {
        var entity = await context.Transactions.AsNoTracking().SingleOrDefaultAsync(t => t.UserId == userId && t.RequestId == requestId, cancellationToken);
        return entity is null ? null : ToDomain(entity);
    }

    public async Task<FinancialTransaction> AddOrGetAsync(FinancialTransaction transaction, CancellationToken cancellationToken = default)
    {
        await using var scope = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var request = transaction.Request;
        var replay = await FindByRequestIdAsync(transaction.UserId, request.RequestId, cancellationToken);
        if (replay is not null) return replay;

        var accounts = await context.Accounts.FromSqlInterpolated($"SELECT * FROM public.accounts WHERE id={request.AccountId} AND user_id={transaction.UserId} FOR SHARE")
            .AsNoTracking().ToListAsync(cancellationToken);
        var account = accounts.SingleOrDefault();
        if (account is null) throw new TransactionException(AccountErrorCodes.NotFound, "Счет не найден.");
        if (account.IsArchived) throw new TransactionException(AccountErrorCodes.Archived, "Счет находится в архиве.");

        await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.transactions(id,user_id,request_id,account_id,category_id,type,amount,operation_date,comment) VALUES ({transaction.Id},{transaction.UserId},{request.RequestId},{request.AccountId},{request.CategoryId},{(int)request.Type},{request.Amount},{request.OperationDate},{request.Comment}) ON CONFLICT (user_id,request_id) DO NOTHING", cancellationToken);
        var saved = await FindByRequestIdAsync(transaction.UserId, request.RequestId, cancellationToken)
            ?? throw new InvalidOperationException("Операция не сохранена.");
        if (scope is not null)
        {
            await scope.CommitAsync(cancellationToken);
        }
        return saved;
    }

    public async Task<TransactionHistoryPage> GetHistoryAsync(
        Guid userId, TransactionHistoryRequest request, CancellationToken cancellationToken = default)
    {
        var query = context.Transactions.AsNoTracking().Where(t => t.UserId == userId);
        if (request.From is DateOnly from) query = query.Where(t => t.OperationDate >= from);
        if (request.ToExclusive is DateOnly to) query = query.Where(t => t.OperationDate < to);
        if (!string.IsNullOrEmpty(request.Search))
        {
            var escaped = request.Search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            var pattern = "%" + escaped + "%";
            query = query.Where(t => EF.Functions.ILike(t.Comment ?? "", pattern, "\\") ||
                EF.Functions.ILike(t.Category.Name, pattern, "\\") || EF.Functions.ILike(t.Account.Name, pattern, "\\"));
        }
        var total = await query.CountAsync(cancellationToken);
        var entities = await query.OrderByDescending(t => t.OperationDate).ThenBy(t => t.Id)
            .Skip((request.Page - 1) * request.PageSize).Take(request.PageSize).ToArrayAsync(cancellationToken);
        return new(entities.Select(ToDomain).ToArray(), total);
    }

    public async Task<TransactionReportDataDto> GetReportDataAsync(
        Guid userId, DateOnly from, DateOnly toExclusive, CancellationToken cancellationToken = default)
    {
        var history = context.Transactions.AsNoTracking().Where(t => t.UserId == userId && t.OperationDate < toExclusive);
        var byAccount = await history.GroupBy(t => t.AccountId).Select(g => new AccountActivityDto(g.Key,
            g.Sum(t => t.OperationDate < from ? (t.Type == 0 ? t.Amount : -t.Amount) : 0m),
            g.Sum(t => t.OperationDate >= from && t.Type == 0 ? t.Amount : 0m),
            g.Sum(t => t.OperationDate >= from && t.Type == 1 ? t.Amount : 0m))).ToArrayAsync(cancellationToken);
        var byCategory = await GetExpenseTotalsAsync(userId, from, toExclusive, cancellationToken);
        return new(byAccount, byCategory);
    }

    public Task<decimal> GetExpenseTotalAsync(ExpenseSummaryRequest request, CancellationToken cancellationToken = default) =>
        context.Transactions.Where(t => t.UserId == request.UserId && t.CategoryId == request.CategoryId && t.Type == 1 &&
            t.OperationDate >= request.From && t.OperationDate < request.ToExclusive)
            .SumAsync(t => t.Amount, cancellationToken);

    public async Task<IReadOnlyList<CategoryTotalDto>> GetExpenseTotalsAsync(
        Guid userId, DateOnly from, DateOnly toExclusive, CancellationToken cancellationToken = default) =>
        await context.Transactions.AsNoTracking()
            .Where(t => t.UserId == userId && t.Type == 1 && t.OperationDate >= from && t.OperationDate < toExclusive)
            .GroupBy(t => t.CategoryId).Select(g => new CategoryTotalDto(g.Key, g.Sum(t => t.Amount)))
            .ToArrayAsync(cancellationToken);

    private static FinancialTransaction ToDomain(Entities.Transaction entity) => new(entity.Id, entity.UserId,
        new(entity.RequestId, entity.AccountId, entity.CategoryId, (TransactionType)entity.Type, entity.Amount, entity.OperationDate, entity.Comment));
}
