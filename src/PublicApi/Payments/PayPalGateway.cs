using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>One catch ladder for every SDK call: SDK failures become <see cref="PayPalCallException"/>.</summary>
internal static class PayPalGateway
{
    public static (IReadOnlyList<string> Issues, string? DebugId) FromError(Error? e) =>
        e is null ? (Array.Empty<string>(), null)
                  : ((e.Details?.Select(d => d.Issue).ToList() ?? new List<string>()).Prepend(e.Name ?? "").Where(x => x != "").ToList(), e.DebugId);

    public static (IReadOnlyList<string> Issues, string? DebugId) FromTokenError(ErrorPaymentMethodTokens? e) =>
        e is null ? (Array.Empty<string>(), null)
                  : ((e.Details?.Select(d => d.Issue).ToList() ?? new List<string>()).Prepend(e.Name ?? "").Where(x => x != "").ToList(), e.DebugId);

    /// <param name="pick">Reads the typed error body of this operation's error type (never the request body).</param>
    public static async Task<T> CallAsync<T, TErr>(string op, ILogger log, Func<Task<T>> call,
        Func<TErr, (IReadOnlyList<string> Issues, string? DebugId)> pick) where TErr : ApiError
    {
        try
        {
            var result = await call();
            log.LogInformation("PayPal {Operation} succeeded", op);
            return result;
        }
        catch (ApiException<TErr> ex)
        {
            var (issues, debugId) = pick(ex.Error);
            log.LogWarning("PayPal {Operation} failed: HTTP {Status} issues={Issues} debug_id={DebugId}", op, (int)ex.StatusCode, string.Join(",", issues), debugId);
            throw new PayPalCallException(op, ex.StatusCode, issues, debugId, false, ex);
        }
        catch (ApiException ex) // includes ResponseDeserializationException and any undeclared status
        {
            log.LogWarning("PayPal {Operation} failed: HTTP {Status} ({Kind})", op, (int)ex.StatusCode, ex.GetType().Name);
            throw new PayPalCallException(op, ex.StatusCode, Array.Empty<string>(), null,
                (int)ex.StatusCode is >= 200 and < 300, ex);
        }
        catch (SdkException ex) when (ex is SdkConnectionException)
        {
            log.LogWarning("PayPal {Operation} got no usable answer ({Kind})", op, ex.GetType().Name);
            throw new PayPalCallException(op, null, Array.Empty<string>(), null, true, ex);
        }
        catch (AuthSchemeException ex)
        {
            log.LogError("PayPal {Operation}: credentials missing or rejected", op);
            throw new PayPalCallException(op, null, new[] { "AUTHENTICATION_FAILED" }, null, false, ex);
        }
    }

    // Typed shortcuts -------------------------------------------------------------------------------------------
    public static Task<T> Orders<T, TErr>(string op, ILogger log, Func<Task<T>> call, Func<TErr, Error?> body) where TErr : ApiError =>
        CallAsync<T, TErr>(op, log, call, e => FromError(body(e)));

    public static Task<T> Tokens<T, TErr>(string op, ILogger log, Func<Task<T>> call, Func<TErr, ErrorPaymentMethodTokens?> body) where TErr : ApiError =>
        CallAsync<T, TErr>(op, log, call, e => FromTokenError(body(e)));

    public static string Money(decimal value) => value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    public static decimal? ParseMoney(string? v) =>
        decimal.TryParse(v, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
}
