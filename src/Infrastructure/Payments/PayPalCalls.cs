using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public readonly record struct PayPalErr(string? Name, string? Message, string? DebugId, string? Issue);

/// <summary>
/// One place that turns SDK failures into <see cref="PaymentException"/>. The body of the call
/// (which may contain card data) is never logged; only the operation, status and PayPal debug id are.
/// </summary>
public static class PayPalCalls
{
    public static async Task<T> Call<T, TErr>(ILogger log, string op, Func<Task<T>> call, Func<TErr, PayPalErr> read)
        where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex)
        {
            throw Translate(log, op, (int)ex.StatusCode, read(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // A 2xx we cannot read leaves the outcome unknown; a non-2xx keeps its status.
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw Unknown(log, op, ex);
            throw Translate(log, op, (int)ex.StatusCode, default, ex);
        }
        catch (ApiException ex)
        {
            throw Translate(log, op, (int)ex.StatusCode, default, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            throw Unknown(log, op, ex);
        }
        catch (AuthSchemeException ex)
        {
            log.LogError(ex, "PayPal {Operation}: credentials missing or rejected", op);
            throw new PaymentException(502, "paypal_auth_failed", "The payment provider rejected this application's credentials.", null, ex);
        }
    }

    /// <summary>Runs <paramref name="call"/>; if the connection dies the outcome is unknown, so the same call (same PayPal request id) is replayed once.</summary>
    public static async Task<T> Replayable<T, TErr>(ILogger log, string op, Func<Task<T>> call, Func<TErr, PayPalErr> read)
        where TErr : ApiError
    {
        try { return await Call(log, op, call, read); }
        catch (PaymentException ex) when (ex.Code == "outcome_unknown")
        {
            log.LogWarning("PayPal {Operation}: unknown outcome, replaying with the same request id", op);
            return await Call(log, op, call, read);
        }
    }

    private static PaymentException Unknown(ILogger log, string op, Exception ex)
    {
        log.LogWarning("PayPal {Operation}: no usable response ({Type})", op, ex.GetType().Name);
        return new PaymentException(504, "outcome_unknown",
            "The payment provider did not answer, so the outcome is unknown. Repeat the same request; it is safe to do so.", null, ex);
    }

    private static PaymentException Translate(ILogger log, string op, int status, PayPalErr e, Exception inner)
    {
        log.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} {Issue} debug_id={DebugId}", op, status, e.Name, e.Issue, e.DebugId);
        var detail = string.Join(" ", new[] { e.Message, e.Issue }.Where(s => !string.IsNullOrWhiteSpace(s)));
        // 401/403: our credentials; 5xx: provider. Neither is the caller's to fix.
        if (status is 401 or 403)
            return new PaymentException(502, "paypal_auth_failed", "The payment provider rejected this application's credentials.", e.DebugId, inner);
        if (status is >= 400 and < 500)
        {
            var mapped = status == 404 ? 404 : status == 409 ? 409 : status == 400 ? 400 : 422;
            var code = (e.Issue ?? e.Name ?? "paypal_rejected").ToLowerInvariant();
            return new PaymentException(mapped, code, $"PayPal refused the request ({op}): {detail}".Trim(), e.DebugId, inner)
            { };
        }
        return new PaymentException(502, "paypal_unavailable", $"The payment provider failed ({op}, HTTP {status}).", e.DebugId, inner);
    }

    public static PayPalErr From(PayPalServerSdk.Models.Error? e) =>
        e is null ? default : new PayPalErr(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    public static PayPalErr From(PayPalServerSdk.Models.ErrorPaymentMethodTokens? e) =>
        e is null ? default : new PayPalErr(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    public static string Amount(decimal v) => decimal.Round(v, 2, MidpointRounding.AwayFromZero).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    public static decimal? ParseAmount(string? v) =>
        decimal.TryParse(v, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    public static DateTimeOffset? ParseTime(string? v) =>
        DateTimeOffset.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
