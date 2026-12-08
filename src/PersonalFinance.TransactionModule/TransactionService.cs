using PersonalFinance.Contracts.Accounts;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Contracts.Validation;

namespace PersonalFinance.TransactionModule;

public sealed class TransactionService(
    ITransactionRepository repository,
    IAccountValidationService accountValidation,
    TimeProvider? timeProvider = null) : ITransactionService
{
    public async Task<CategoryDto> CreateCategoryAsync(
        Guid userId,
        CreateCategoryRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureUser(userId);
        ArgumentNullException.ThrowIfNull(request);
        EnsureType(request.Type);
        var name = request.Name?.Trim();
        if (!FinanceValidation.IsValidName(name))
        {
            throw Error(TransactionErrorCodes.InvalidName, FinanceValidation.NameError);
        }

        var category = new Category(Guid.NewGuid(), userId, name, request.Type);
        await repository.AddCategoryAsync(category, cancellationToken);
        return ToDto(category);
    }

    public async Task<IReadOnlyList<CategoryDto>> GetCategoriesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureUser(userId);
        var categories = await repository.GetCategoriesAsync(userId, cancellationToken);
        return categories.Select(ToDto).ToArray();
    }

    public async Task<TransactionDto> RegisterAsync(
        Guid userId,
        CreateTransactionRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureUser(userId);
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestId == Guid.Empty)
        {
            throw Error(TransactionErrorCodes.InvalidRequestId, "Укажите идентификатор запроса.");
        }

        var existing = await repository.FindByRequestIdAsync(userId, request.RequestId, cancellationToken);
        if (existing is not null)
        {
            return ResolveReplay(existing, request);
        }

        EnsureType(request.Type);
        if (!FinanceValidation.IsValidPositiveAmount(request.Amount))
        {
            throw Error(TransactionErrorCodes.InvalidAmount, FinanceValidation.AmountError);
        }

        if (!FinanceValidation.IsValidComment(request.Comment))
        {
            throw Error(TransactionErrorCodes.InvalidComment, FinanceValidation.CommentError);
        }

        if (!FinanceValidation.IsValidOperationDate(request.OperationDate, FinanceValidation.Today(timeProvider)))
        {
            throw Error(TransactionErrorCodes.InvalidOperationDate, FinanceValidation.OperationDateError);
        }

        var validation = await ValidateAccountAsync(new(userId, request.AccountId), cancellationToken);
        if (!validation.IsValid)
        {
            throw Error(validation.ErrorCode ?? AccountErrorCodes.NotFound, "Счет недоступен для регистрации операции.");
        }

        var category = await repository.GetCategoryAsync(userId, request.CategoryId, cancellationToken);
        if (category is null)
        {
            throw Error(TransactionErrorCodes.CategoryNotFound, "Категория не найдена.");
        }

        if (category.Type != request.Type)
        {
            throw Error(TransactionErrorCodes.InvalidCategoryType, "Тип категории не соответствует типу операции.");
        }

        var saved = await repository.AddOrGetAsync(new(Guid.NewGuid(), userId, request), cancellationToken);
        return ResolveReplay(saved, request);
    }

    public async Task<TransactionPageDto> GetHistoryAsync(
        Guid userId,
        TransactionHistoryRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureUser(userId);
        ArgumentNullException.ThrowIfNull(request);
        if (request.From.HasValue && request.ToExclusive.HasValue && request.From >= request.ToExclusive)
            throw Error(TransactionErrorCodes.InvalidPeriod, "Начало периода должно быть раньше конца.");
        if (request.Page < 1 || request.PageSize < 1 || request.PageSize > TransactionHistoryRequest.MaxPageSize ||
            (long)(request.Page - 1) * request.PageSize > int.MaxValue)
            throw Error(TransactionErrorCodes.InvalidPage, "Укажите страницу от 1 и размер страницы от 1 до 100.");
        var search = request.Search?.Trim();
        if (search?.Length > TransactionHistoryRequest.MaxSearchLength)
            throw Error(TransactionErrorCodes.InvalidSearch, "Поисковый запрос должен содержать не более 150 символов.");
        var history = await repository.GetHistoryAsync(userId, request with { Search = search }, cancellationToken);
        return new(history.Items.Select(ToDto).ToArray(), request.Page, request.PageSize, history.TotalCount);
    }

    public Task<TransactionReportDataDto> GetReportDataAsync(
        Guid userId, DateOnly from, DateOnly toExclusive, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureUser(userId);
        if (from >= toExclusive)
            throw Error(TransactionErrorCodes.InvalidPeriod, "Начало периода должно быть раньше конца.");
        return repository.GetReportDataAsync(userId, from, toExclusive, cancellationToken);
    }

    public async Task<ExpenseSummaryResult> GetTotalAsync(
        ExpenseSummaryRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        EnsureUser(request.UserId);
        if (request.From >= request.ToExclusive)
        {
            return new(false, null, TransactionErrorCodes.InvalidPeriod);
        }

        var category = await repository.GetCategoryAsync(request.UserId, request.CategoryId, cancellationToken);
        if (category is null)
        {
            return new(false, null, TransactionErrorCodes.CategoryNotFound);
        }

        if (category.Type != TransactionType.Expense)
        {
            return new(false, null, TransactionErrorCodes.InvalidCategoryType);
        }

        var total = await repository.GetExpenseTotalAsync(request, cancellationToken);
        return new(true, total, null);
    }

    public async Task<ExpenseTotalsResult> GetTotalsAsync(ExpenseTotalsRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        EnsureUser(request.UserId);
        if (request.From >= request.ToExclusive)
            return new(false, null, TransactionErrorCodes.InvalidPeriod);
        return new(true, await repository.GetExpenseTotalsAsync(request.UserId, request.From, request.ToExclusive, cancellationToken), null);
    }

    private async Task<ValidationResult> ValidateAccountAsync(AccountCheckRequest request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var result = await accountValidation.ValidateAsync(request, timeout.Token).WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Error(AccountErrorCodes.ValidationTimeout,
                "Проверка счёта не завершилась за 2 секунды. Попробуйте ещё раз.");
        }
    }

    private static TransactionDto ResolveReplay(FinancialTransaction existing, CreateTransactionRequest request)
    {
        if (existing.Request != request)
        {
            throw Error(TransactionErrorCodes.RequestConflict, "Идентификатор запроса уже использован для другой операции.");
        }

        return ToDto(existing);
    }

    private static void EnsureUser(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            throw Error(TransactionErrorCodes.InvalidUser, "Пользователь не определен.");
        }
    }

    private static void EnsureType(TransactionType type)
    {
        if (!Enum.IsDefined(type))
        {
            throw Error(TransactionErrorCodes.InvalidType, "Неизвестный тип операции.");
        }
    }

    private static TransactionException Error(string code, string message) => new(code, message);

    private static CategoryDto ToDto(Category category) => new(category.Id, category.Name, category.Type);

    private static TransactionDto ToDto(FinancialTransaction transaction) => new(
        transaction.Id,
        transaction.Request.AccountId,
        transaction.Request.CategoryId,
        transaction.Request.Type,
        transaction.Request.Amount,
        transaction.Request.OperationDate,
        transaction.Request.Comment);
}
