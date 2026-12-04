using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing.Services;

/// <summary>
/// The one place SDK calls go through: bounds the whole request, and turns every SDK failure into a
/// <see cref="BillingException"/> with a caller-safe status and reason.
/// </summary>
public class MaxioGateway : IDisposable
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private readonly ILogger<MaxioGateway> _logger;
    private CancellationTokenSource? _budget;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    private CancellationToken _requestAborted;

    /// <summary>Starts the total budget for this HTTP request, linked to the caller's own cancellation.</summary>
    public CancellationToken Begin(CancellationToken requestAborted)
    {
        _requestAborted = requestAborted;
        if (_budget == null)
        {
            _budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            _budget.CancelAfter(Budget);
        }
        return _budget.Token;
    }

    /// <summary>A read (or a write whose outcome needs no settling).</summary>
    public async Task<T> Run<T>(Func<CancellationToken, Task<T>> call)
    {
        var ct = _budget?.Token ?? CancellationToken.None;
        try
        {
            return await call(ct);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex, outcomeUnknown: false);
        }
    }

    /// <summary>
    /// A write. When the connection fails after Maxio may have acted, <paramref name="settle"/> re-reads Maxio and
    /// returns the settled result, or null when the write demonstrably did not happen.
    /// </summary>
    public async Task<T> Write<T>(Func<CancellationToken, Task<T>> call, Func<CancellationToken, Task<T?>> settle) where T : class
    {
        var ct = _budget?.Token ?? CancellationToken.None;
        try
        {
            return await call(ct);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio write outcome unknown; re-reading to settle it");
            try
            {
                // The re-read runs on its own short budget: the call's budget may be what ran out.
                using var settleCts = CancellationTokenSource.CreateLinkedTokenSource(_requestAborted);
                settleCts.CancelAfter(TimeSpan.FromSeconds(15));
                var settled = await settle(settleCts.Token);
                if (settled != null) return settled;
            }
            catch (Exception inner) when (inner is not BillingException)
            {
                _logger.LogError(inner, "Could not settle an unknown Maxio write outcome");
            }
            throw new BillingException(502, "The billing system did not answer and the outcome of the change is unknown; check the subscription before retrying.", ex);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex, outcomeUnknown: false);
        }
    }

    public BillingException Translate(Exception ex, bool outcomeUnknown)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio returned an unreadable body (status {Status})", (int)rde.StatusCode);
                return new BillingException(502, "The billing system returned a response that could not be processed.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                var reason = Describe(api);
                _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Reason}", status, api.Method, api.RequestUri?.AbsolutePath, reason);
                if (status == 404) return new BillingException(404, reason ?? "Not found in the billing system.", ex);
                if (status == 422 || status == 400) return new BillingException(422, reason ?? "The billing system rejected the request.", ex);
                if (status == 409) return new BillingException(409, reason ?? "Conflict in the billing system.", ex);
                if (status == 429) return new BillingException(503, "The billing system is temporarily unavailable.", ex);
                return new BillingException(502, "The billing system could not process the request.", ex);
            case SdkTimeoutException:
                return new BillingException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                return new BillingException(502, "The billing system is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or were refused");
                return new BillingException(502, "The billing system is not available.", ex);
            case OperationCanceledException:
                return _requestAborted.IsCancellationRequested
                    ? new BillingException(499, "The request was cancelled.", ex)
                    : new BillingException(504, "The billing request took too long.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Maxio");
                return new BillingException(502, "The billing system could not process the request.", ex);
        }
    }

    private static string? Describe(ApiException api)
    {
        string? Join(ErrorListResponse1 e) => string.Join("; ", e.Errors);
        string? list = api switch
        {
            ApiException<PauseSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<ResumeSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<ReactivateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<UpdateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<CreateProductFamilyError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<CreateProductError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<CancelSubscriptionError> => "The subscription could not be cancelled.",
            ApiException<CreateProductCurrencyPricesError> => "The currency price was rejected (is the currency enabled for the site?).",
            ApiException<UpdateProductCurrencyPricesError> => "The currency price update was rejected.",
            ApiException<CreateProductPricePointError> => "The price point was rejected.",
            ApiException<CreateCustomerError> => "The customer could not be created.",
            _ => null,
        };
        return string.IsNullOrWhiteSpace(list) ? null : list;
    }

    public void Dispose() => _budget?.Dispose();
}
