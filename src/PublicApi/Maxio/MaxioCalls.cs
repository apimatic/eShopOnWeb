using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one error ladder every Maxio call goes through: SDK failures become a <see cref="BillingException"/> with a
/// caller-safe reason and a status that keeps "you sent something wrong" apart from "billing is unavailable".
/// </summary>
public partial class MaxioBillingService
{
    private static readonly SemaphoreSlim MaxioConcurrency = new(4); // Maxio allows 4 simultaneous calls per site

    /// <summary>Case B operation (no typed error body).</summary>
    private async Task<T> RunRaw<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try { return await Guarded(call, ct); }
        catch (ApiException<RawError> ex) { throw FromApi(ex.StatusCode, RawReason(ex.Error), ex); }
        catch (Exception ex) when (ex is not BillingException and not OperationCanceledException) { throw Transport(ex); }
    }

    /// <summary>Case A operation: <paramref name="typed"/> reads the typed body, the raw body is the fallback.</summary>
    private async Task<T> Run<T, TError>(Func<CancellationToken, Task<T>> call, Func<TError, string?> typed, CancellationToken ct)
        where TError : ApiError
    {
        try { return await Guarded(call, ct); }
        catch (ApiException<TError> ex)
        {
            var reason = typed(ex.Error);
            if (reason is null && ex.Error.TryGetRawError(out var raw)) reason = RawReason(raw);
            throw FromApi(ex.StatusCode, reason, ex);
        }
        catch (Exception ex) when (ex is not BillingException and not OperationCanceledException) { throw Transport(ex); }
    }

    private static async Task<T> Guarded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        await MaxioConcurrency.WaitAsync(ct);
        try { return await call(ct); }
        finally { MaxioConcurrency.Release(); }
    }

    private BillingException FromApi(HttpStatusCode status, string? reason, ApiException ex)
    {
        var code = (int)status;
        var text = string.IsNullOrWhiteSpace(reason) ? "no detail given" : reason;
        _logger.LogWarning("Maxio answered {Status}: {Reason}", code, Truncate(text));

        return code switch
        {
            404 => new BillingException(404, "Billing record not found.", code),
            401 or 403 => new BillingException(502, "Billing is temporarily unavailable.", code),
            429 => new BillingException(503, "Billing is busy, try again shortly.", code),
            >= 500 => new BillingException(502, "Billing is temporarily unavailable.", code, outcomeUnknown: true, inner: ex),
            _ => new BillingException(422, $"Billing refused the request: {text}", code),
        };
    }

    private BillingException Transport(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                var ok = (int)rde.StatusCode is >= 200 and < 300;
                _logger.LogError(rde, "Maxio returned an unreadable body ({Status})", (int)rde.StatusCode);
                return ok
                    ? new BillingException(502, "Billing returned an answer that could not be processed.", (int)rde.StatusCode, outcomeUnknown: true, inner: rde)
                    : new BillingException(422, "Billing refused the request.", (int)rde.StatusCode);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new BillingException(504, "Billing did not answer in time.", outcomeUnknown: true, inner: ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new BillingException(504, "Billing could not be reached.", outcomeUnknown: true, inner: ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new BillingException(502, "Billing is temporarily unavailable.", inner: ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Maxio");
                return new BillingException(502, "Billing is temporarily unavailable.", outcomeUnknown: true, inner: ex);
        }
    }

    private static string RawReason(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return string.Empty; }
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];

    // Typed error bodies, read inside the typed catch (the accessors live on the concrete error type).
    private static string? List(ErrorListResponse1? l) => l is null ? null : string.Join("; ", l.Errors);
    private static string? Json(object? o) => o is null ? null : JsonSerializer.Serialize(o);

    private static string? Reason(CreateProductError e) => e.TryGetErrorListResponse1(out var l) ? List(l) : null;
    private static string? Reason(CreateProductFamilyError e) => e.TryGetErrorListResponse1(out var l) ? List(l) : null;
    private static string? Reason(CreateCustomerError e) => e.TryGetCustomerErrorResponse1(out var l) ? Json(l) : null;
    private static string? Reason(CreateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? List(l) : null;
    private static string? Reason(UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? List(l) : null;
    private static string? Reason(PauseSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? List(l) : null;
    private static string? Reason(ResumeSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? List(l) : null;
    private static string? Reason(ReactivateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? List(l) : null;
    private static string? Reason(MigrateSubscriptionProductError e) => e.TryGetErrorListResponse1(out var l) ? List(l) : null;
    private static string? Reason(CreateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var l) ? Json(l) : null;
    private static string? Reason(UpdateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var l) ? Json(l) : null;
    private static string? Reason(FindSubscriptionError e) => null;
    private static string? Reason(CancelSubscriptionError e) =>
        e.TryGetCancelSubscriptionErrorResponse(out var l)
            ? (l.TryGetErrorListResponse1(out var list) ? List(list) : Json(l))
            : null;
}
