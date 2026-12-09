using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place Maxio is called from. Bounds every request with a single total budget and
/// translates SDK failures into <see cref="BillingException"/>s with a caller-safe status and reason.
/// </summary>
public sealed class MaxioGateway : IDisposable
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private readonly ILogger<MaxioGateway> _logger;
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken _requestAborted;

    public MaxioAdvancedBillingClient Client { get; }
    public CancellationToken Token => _cts.Token;

    public MaxioGateway(MaxioAdvancedBillingClient client, IHttpContextAccessor accessor, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
        _requestAborted = accessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(_requestAborted);
        _cts.CancelAfter(Budget);
    }

    public void Dispose() => _cts.Dispose();

    /// <summary>A read, or a write whose outcome is never ambiguous.</summary>
    public async Task<T> Call<T>(Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call)
    {
        try
        {
            return await call(Client, _cts.Token);
        }
        catch (Exception ex) when (ShouldTranslate(ex))
        {
            throw Translate(ex);
        }
    }

    /// <summary>
    /// A write. When the connection fails after Maxio may have acted, <paramref name="settle"/> re-reads Maxio
    /// to establish what happened; null from it means the outcome is still unknown.
    /// </summary>
    public async Task<T> Write<T>(
        Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call,
        Func<MaxioAdvancedBillingClient, CancellationToken, Task<T?>> settle) where T : class
    {
        try
        {
            return await call(Client, _cts.Token);
        }
        catch (Exception ex) when (ex is SdkConnectionException || (ex is OperationCanceledException && BudgetExpired))
        {
            // The write may have landed: re-read with a fresh, short budget before answering.
            using var settleCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var settled = await settle(Client, settleCts.Token);
                if (settled != null)
                    return settled;
            }
            catch (Exception inner)
            {
                _logger.LogWarning(inner, "Could not settle the outcome of a Maxio write");
            }
            _logger.LogError(ex, "Maxio write outcome unknown");
            throw new BillingException(502, "The billing system did not answer; the outcome of the change is unknown. Read the subscription again before retrying.", ex);
        }
        catch (Exception ex) when (ShouldTranslate(ex))
        {
            throw Translate(ex);
        }
    }

    private bool BudgetExpired => _cts.IsCancellationRequested && !_requestAborted.IsCancellationRequested;

    private bool ShouldTranslate(Exception ex) =>
        ex is not BillingException && !(ex is OperationCanceledException && _requestAborted.IsCancellationRequested);

    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rd:
                _logger.LogError(rd, "Maxio returned an unreadable response (HTTP {Status})", (int)rd.StatusCode);
                return (int)rd.StatusCode >= 400 && (int)rd.StatusCode < 500
                    ? FromStatus((int)rd.StatusCode, null, rd)
                    : new BillingException(502, "The billing system returned a response that could not be processed.", rd);
            case ApiException api:
                return FromStatus((int)api.StatusCode, Describe(api), api);
            case SdkTimeoutException to:
                _logger.LogError(to, "Maxio call timed out");
                return new BillingException(504, "The billing system did not answer in time.", to);
            case SdkConnectionException cn:
                _logger.LogError(cn, "Maxio unreachable");
                return new BillingException(502, "The billing system is unreachable.", cn);
            case AuthSchemeException au:
                _logger.LogError(au, "Maxio credentials are missing or rejected");
                return new BillingException(502, "The billing system is not available.", au);
            case OperationCanceledException oc:
                return new BillingException(504, "The request took too long.", oc);
            default:
                _logger.LogError(ex, "Unexpected failure calling Maxio");
                return new BillingException(502, "The billing system is not available.", ex);
        }
    }

    private BillingException FromStatus(int status, string? detail, Exception inner)
    {
        if (status is 401 or 403)
        {
            _logger.LogError(inner, "Maxio rejected our credentials (HTTP {Status})", status);
            return new BillingException(502, "The billing system is not available.", inner);
        }
        if (status == 429)
            return new BillingException(503, "The billing system is busy; try again shortly.", inner);
        if (status == 404)
            return new BillingException(404, detail ?? "Not found in the billing system.", inner);
        if (status >= 500)
        {
            _logger.LogError(inner, "Maxio server error (HTTP {Status})", status);
            return new BillingException(502, "The billing system failed to process the request.", inner);
        }
        _logger.LogWarning("Maxio refused a request (HTTP {Status}): {Detail}", status, detail);
        return new BillingException(409, detail ?? $"The billing system refused the request (HTTP {status}).", inner);
    }

    private static string? Describe(ApiException ex)
    {
        string? text = ex switch
        {
            ApiException<RawError> e => Trim(e.Error.ReadAsString()),
            ApiException<CreateProductError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l.Errors : null),
            ApiException<CreateProductFamilyError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l.Errors : null),
            ApiException<CreateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l.Errors : null),
            ApiException<UpdateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l.Errors : null),
            ApiException<PauseSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l.Errors : null),
            ApiException<ResumeSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l.Errors : null),
            ApiException<ReactivateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l.Errors : null),
            ApiException<MigrateSubscriptionProductError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l.Errors : null),
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null
                ? Trim(string.Join("; ", m.Errors.Select(kv => kv.Key + ": " + kv.Value.ToString()))) : null,
            _ => null
        };
        return string.IsNullOrWhiteSpace(text) ? null : "The billing system refused the request: " + text;
    }

    private static string? List(IReadOnlyList<string>? errors) =>
        errors == null ? null : Trim(string.Join("; ", errors));

    private static string? Trim(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > 300 ? s[..300] : s;
    }
}
