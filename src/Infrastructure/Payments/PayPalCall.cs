using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>What PayPal said about a failure, reduced to caller-safe fields.</summary>
public sealed record ProviderFailure(int Status, string? Name, string? Issue, string? Message, string? DebugId)
{
    public bool HasIssue(string issue) => string.Equals(Issue, issue, StringComparison.OrdinalIgnoreCase);
    public override string ToString() => $"PayPal HTTP {Status} {Name} {Issue} {Message} (debug_id {DebugId})".Trim();
}

/// <summary>Raised for a PayPal refusal; carries the PayPal fields so call sites can decide.</summary>
public sealed class PayPalRefusedException : Exception
{
    public ProviderFailure Failure { get; }
    public PayPalRefusedException(ProviderFailure failure) : base(failure.ToString()) { Failure = failure; }
}

/// <summary>Raised when the outcome of a write is unknown (transport failure/timeout/unreadable 2xx).</summary>
public sealed class PayPalUnknownOutcomeException : Exception
{
    public PayPalUnknownOutcomeException(string message, Exception inner) : base(message, inner) { }
}

internal static class PayPalCall
{
    private static ProviderFailure FromError(int status, Error? e) =>
        new(status, e?.Name, e?.Details?.FirstOrDefault()?.Issue, e?.Message, e?.DebugId);

    private static ProviderFailure FromTokenError(int status, ErrorPaymentMethodTokens? e) =>
        new(status, e?.Name, e?.Details?.FirstOrDefault()?.Issue, e?.Message, e?.DebugId);

    /// <summary>Runs a call whose operation has a typed <c>Error</c> body.</summary>
    public static async Task<T> Run<T, TErr>(Func<Task<T>> call, Func<TErr, Error?> read) where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex) { throw new PayPalRefusedException(FromError((int)ex.StatusCode, read(ex.Error))); }
        catch (ApiException<RawError> ex) { throw new PayPalRefusedException(new((int)ex.StatusCode, null, null, null, null)); }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
        { throw new PayPalUnknownOutcomeException("PayPal answered with a body that could not be read.", ex); }
        catch (ApiException ex) { throw new PayPalRefusedException(new((int)ex.StatusCode, null, null, null, null)); }
        catch (SdkConnectionException ex) { throw new PayPalUnknownOutcomeException("PayPal did not answer.", ex); }
        catch (AuthSchemeException ex) { throw new PaymentException(502, "paypal_auth", "The payment provider rejected this application's credentials.", ex); }
    }

    public static async Task<T> RunVault<T, TErr>(Func<Task<T>> call, Func<TErr, ErrorPaymentMethodTokens?> read) where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex) { throw new PayPalRefusedException(FromTokenError((int)ex.StatusCode, read(ex.Error))); }
        catch (ApiException<RawError> ex) { throw new PayPalRefusedException(new((int)ex.StatusCode, null, null, null, null)); }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
        { throw new PayPalUnknownOutcomeException("PayPal answered with a body that could not be read.", ex); }
        catch (ApiException ex) { throw new PayPalRefusedException(new((int)ex.StatusCode, null, null, null, null)); }
        catch (SdkConnectionException ex) { throw new PayPalUnknownOutcomeException("PayPal did not answer.", ex); }
        catch (AuthSchemeException ex) { throw new PaymentException(502, "paypal_auth", "The payment provider rejected this application's credentials.", ex); }
    }

    /// <summary>Case B operations (<c>ApiException&lt;RawError&gt;</c>).</summary>
    public static async Task<T> RunRaw<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw new PayPalRefusedException(new((int)ex.StatusCode, null, null, null, null)); }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
        { throw new PayPalUnknownOutcomeException("PayPal answered with a body that could not be read.", ex); }
        catch (ApiException ex) { throw new PayPalRefusedException(new((int)ex.StatusCode, null, null, null, null)); }
        catch (SdkConnectionException ex) { throw new PayPalUnknownOutcomeException("PayPal did not answer.", ex); }
        catch (AuthSchemeException ex) { throw new PaymentException(502, "paypal_auth", "The payment provider rejected this application's credentials.", ex); }
    }

    /// <summary>
    /// A write that carries a PayPal-Request-Id is re-sent once after an unknown outcome: PayPal replays its
    /// original answer for the same id, so a write that landed is answered, not repeated.
    /// </summary>
    public static async Task<T> Replay<T>(Func<Task<T>> write)
    {
        try { return await write(); }
        catch (PayPalUnknownOutcomeException)
        {
            try { return await write(); }
            catch (PayPalUnknownOutcomeException ex)
            {
                throw new PaymentException(502, "unknown_outcome",
                    "PayPal did not answer and the outcome is unknown; repeat the same request to settle it.", ex);
            }
        }
    }

    public static string Money(decimal value) => value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    public static decimal? ParseMoney(string? v) =>
        decimal.TryParse(v, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>Maps a PayPal refusal to a caller-facing error.</summary>
    public static PaymentException ToPayment(PayPalRefusedException ex, string action)
    {
        var f = ex.Failure;
        var detail = string.Join(" ", new[] { f.Name, f.Issue, f.Message }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var debug = f.DebugId is null ? "" : $" (PayPal debug id {f.DebugId})";
        var status = f.Status is 401 or 403 or 429 or >= 500 ? 502 : f.Status == 404 ? 409 : 422;
        return new PaymentException(status, "paypal_refused", $"PayPal could not {action}: {detail}{debug}".Replace("  ", " "), ex);
    }
}
