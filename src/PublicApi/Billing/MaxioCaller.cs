using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Raised when a Maxio write may have been applied but its response was lost.</summary>
public class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(Exception inner) : base("The outcome of the Maxio write is unknown.", inner) { }
}

/// <summary>
/// One place that bounds every Maxio call with a total budget and translates SDK failures into refusals.
/// Reads link the request's own cancellation; writes run on the budget alone so a hang-up does not cut a started write off.
/// </summary>
public class MaxioCaller
{
    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

    private readonly ILogger<MaxioCaller> _logger;

    public MaxioCaller(ILogger<MaxioCaller> logger)
    {
        _logger = logger;
    }

    public async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(ReadBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            if (requestAborted.IsCancellationRequested) throw;
            throw Translate(ex, write: false, budgetToken: cts.Token);
        }
    }

    /// <summary>Runs a Maxio write. A lost response surfaces as <see cref="UnknownOutcomeException"/> for the caller to settle.</summary>
    public async Task<T> WriteAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken budgetToken)
    {
        try
        {
            return await call(budgetToken);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex, write: true, budgetToken);
        }
    }

    public static CancellationTokenSource NewWriteBudget() => new(WriteBudget);

    private Exception Translate(Exception ex, bool write, CancellationToken budgetToken)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio answered {Status} with an unreadable body", (int)rde.StatusCode);
                if ((int)rde.StatusCode is >= 200 and < 300 && write) return new UnknownOutcomeException(rde);
                return new BillingException(502, "Billing provider returned a response that could not be processed.", rde);
            case ApiException api:
                return FromApi(api);
            case SdkTimeoutException or SdkConnectionException:
                _logger.LogError(ex, "Maxio call failed without a usable response");
                if (write) return new UnknownOutcomeException(ex);
                return new BillingException(503, "Billing provider is unreachable, try again later.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or were rejected");
                return new BillingException(502, "Billing provider is not available.", ex);
            case OperationCanceledException when budgetToken.IsCancellationRequested:
                _logger.LogError("Maxio call exceeded its time budget");
                if (write) return new UnknownOutcomeException(ex);
                return new BillingException(504, "Billing provider did not answer in time.", ex);
            default:
                return ex;
        }
    }

    private BillingException FromApi(ApiException api)
    {
        var status = (int)api.StatusCode;
        var reason = Describe(api);
        if (status is 401 or 403)
        {
            _logger.LogError("Maxio refused our credentials ({Status})", status);
            return new BillingException(502, "Billing provider is not available.", api);
        }
        if (status == 429)
            return new BillingException(503, "Billing provider is busy, try again later.", api);
        if (status >= 500)
        {
            _logger.LogError("Maxio answered {Status}: {Reason}", status, reason);
            return new BillingException(502, "Billing provider failed to process the request.", api);
        }
        _logger.LogWarning("Maxio refused with {Status}: {Reason}", status, reason);
        var mapped = status switch { 404 => 404, 409 => 409, _ => 422 };
        return new BillingException(mapped, reason ?? "The billing provider refused the request.", api);
    }

    private static string? Describe(ApiException api)
    {
        static string? Join(IEnumerable<string>? l) => l == null ? null : string.Join("; ", l);
        static string? Raw(ApiError e) => e.TryGetRawError(out var r) ? Trunc(r.ReadAsString()) : null;
        static string? Map(IReadOnlyDictionary<string, JsonElement>? d) =>
            d == null ? null : string.Join("; ", d.Select(kv => $"{kv.Key}: {kv.Value}"));
        static string? Trunc(string s) => s.Length > 300 ? s[..300] : s;

        return api switch
        {
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(e.Error),
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(e.Error),
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(e.Error),
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(e.Error),
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(e.Error),
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(e.Error),
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(e.Error),
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(e.Error),
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) ? Map(m.Errors) : Raw(e.Error),
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) ? Map(m.Errors) : Raw(e.Error),
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var c) ? Trunc(JsonSerializer.Serialize(c)) : Raw(e.Error),
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var c) ? Trunc(JsonSerializer.Serialize(c)) : Raw(e.Error),
            ApiException<RawError> e => Trunc(e.Error.ReadAsString()),
            _ => null,
        };
    }
}
