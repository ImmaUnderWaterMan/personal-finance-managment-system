using System.Net;
using System.Net.Http;
using PersonalFinance.Contracts.Transactions;

namespace PersonalFinance.Wpf;

public sealed class TransactionSubmission(FinanceApi api)
{
    private Guid? owner;
    private TransactionDto? completed;
    public CreateTransactionRequest? PendingRequest { get; private set; }
    public bool HasUncertainOutcome { get; private set; }
    public bool RequiresOriginalUser => PendingRequest is not null && owner.HasValue && owner != api.CurrentUserId;

    public async Task<TransactionDto> SubmitAsync(CreateTransactionRequest candidate, CancellationToken cancellationToken = default)
    {
        if (RequiresOriginalUser) throw new InvalidOperationException("Войдите под той же учётной записью, с которой отправлялась операция.");
        var request = candidate with { RequestId = PendingRequest?.RequestId ?? Guid.NewGuid() };
        if (PendingRequest is not null && PendingRequest != request)
            throw new InvalidOperationException("Сначала повторите предыдущую операцию без изменения полей: результат её сохранения ещё не подтверждён.");
        if (completed is not null) return completed;
        if (PendingRequest is null) { PendingRequest = request; owner = api.CurrentUserId; }
        try
        {
            completed = await api.SendAsync<TransactionDto>("transactions", PendingRequest, cancellationToken: cancellationToken);
            HasUncertainOutcome = false;
            return completed;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or FinanceApiException)
        {
            var apiError = exception as FinanceApiException;
            var rejected = apiError?.StatusCode is HttpStatusCode status && (int)status is >= 400 and < 500 &&
                status != HttpStatusCode.RequestTimeout && apiError.Code != "REQUEST_CONFLICT";
            if (rejected && !HasUncertainOutcome) { PendingRequest = null; owner = null; }
            else HasUncertainOutcome = true;
            if (HasUncertainOutcome)
                throw new FinanceApiException(exception.Message + " Результат сохранения не подтверждён. Повторите отправку той же операции без изменения полей.",
                    apiError?.StatusCode, apiError?.Code ?? "TRANSACTION_OUTCOME_UNKNOWN", apiError?.IsSessionExpired ?? false);
            throw;
        }
    }
}
