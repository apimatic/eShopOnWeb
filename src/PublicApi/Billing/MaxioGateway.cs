using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one boundary in front of the Maxio SDK: carries the whole-request time budget and turns every
/// SDK failure into a <see cref="BillingFailure"/> (HTTP status + reason). One instance per request.
/// </summary>
public class MaxioGateway : IDisposable
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);
    private static readonly RequestOptions ReadOptions = new() { MaxRetries = 2 };
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioGateway> _logger;
    private readonly CancellationTokenSource _cts;

    public MaxioGateway(MaxioAdvancedBillingClient client, IHttpContextAccessor accessor, ILogger<MaxioGateway> logger)
    {
        _client = client;
        _logger = logger;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(accessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        _cts.CancelAfter(Budget);
    }

    /// <summary>Token for non-Maxio work in the same request (database), sharing the request budget.</summary>
    public CancellationToken Token => _cts.Token;

    public Task<T> Read<T>(Func<MaxioAdvancedBillingClient, RequestOptions, CancellationToken, Task<T>> call) =>
        Run(call, ReadOptions, MaxioErrorKind.Read);

    /// <summary>A write: never resent by the SDK (MaxRetries = 0).</summary>
    public Task<T> Write<T>(MaxioErrorKind kind, Func<MaxioAdvancedBillingClient, RequestOptions, CancellationToken, Task<T>> call) =>
        Run(call, WriteOptions, kind);

    private async Task<T> Run<T>(Func<MaxioAdvancedBillingClient, RequestOptions, CancellationToken, Task<T>> call,
        RequestOptions options, MaxioErrorKind kind)
    {
        try
        {
            return await call(_client, options, _cts.Token);
        }
        catch (ApiException ex)
        {
            // Covers ApiException<TError> (both cases) and ResponseDeserializationException.
            throw Translate(ex, kind);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingFailure(503, "The billing system did not answer in time.", transport: true, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingFailure(503, "The billing system could not be reached.", transport: true, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied");
            throw new BillingFailure(502, "The billing system is not available.", inner: ex);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            throw new BillingFailure(503, "The billing request took too long.", transport: true);
        }
    }

    private BillingFailure Translate(ApiException ex, MaxioErrorKind kind)
    {
        var status = (int)ex.StatusCode;
        var detail = ReasonOf(ex);
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, ex.Method, ex.RequestUri, detail);

        if (ex is ResponseDeserializationException)
        {
            return status is >= 200 and < 300
                ? new BillingFailure(502, "The billing system returned a response that could not be processed.", transport: true, inner: ex)
                : new BillingFailure(status is >= 400 and < 500 && status != 401 && status != 403 && status != 429 ? 409 : 502,
                    "The billing system refused the request.", inner: ex);
        }

        return status switch
        {
            404 => new BillingFailure(404, "Not found in the billing system.", inner: ex),
            401 or 403 => new BillingFailure(502, "The billing system is not available.", inner: ex),
            429 => new BillingFailure(503, "The billing system is busy, try again shortly.", inner: ex),
            422 or 400 => new BillingFailure(kind == MaxioErrorKind.Input ? 422 : 409,
                detail ?? "The billing system refused the request.", inner: ex),
            >= 400 and < 500 => new BillingFailure(409, detail ?? "The billing system refused the request.", inner: ex),
            _ => new BillingFailure(502, "The billing system failed to process the request.", inner: ex)
        };
    }

    private static string? ListOf(ErrorListResponse1? l) => l == null ? null : string.Join("; ", l.Errors);

    private static string? ReasonOf(ApiException ex)
    {
        string? reason = ex switch
        {
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListOf(l) : null,
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListOf(l) : null,
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListOf(l) : null,
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListOf(l) : null,
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListOf(l) : null,
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListOf(l) : null,
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListOf(l) : null,
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListOf(l) : null,
            ApiException<CancelSubscriptionError> e => CancelReason(e.Error),
            ApiException<CreateProductCurrencyPricesError> e =>
                e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null
                    ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"))
                    : null,
            ApiException<RawError> e => Trim(e.Error.ReadAsString()),
            _ => null
        };
        return string.IsNullOrWhiteSpace(reason) ? null : reason;
    }

    private static string? CancelReason(CancelSubscriptionError error)
    {
        if (error.TryGetCancelSubscriptionErrorResponse(out var r))
        {
            if (r.TryGetErrorListResponse1(out var l)) return ListOf(l);
            if (r.TryGetSingleErrorResponse1(out var s)) return s.Error;
        }
        return null;
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;

    public void Dispose() => _cts.Dispose();
}
