using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A PayPal failure translated into caller-safe terms (no SDK type names, no request data).</summary>
public class PayPalException : Exception
{
    public PayPalException(string message, int? providerStatus, string? issue = null, string? debugId = null,
        bool outcomeUnknown = false, Exception? inner = null) : base(message, inner)
    {
        ProviderStatus = providerStatus;
        Issue = issue;
        DebugId = debugId;
        OutcomeUnknown = outcomeUnknown;
    }

    /// <summary>HTTP status PayPal answered with; null when nothing usable answered.</summary>
    public int? ProviderStatus { get; }
    /// <summary>PayPal's fine-grained issue code, e.g. INSTRUMENT_DECLINED.</summary>
    public string? Issue { get; }
    /// <summary>PayPal's correlation id.</summary>
    public string? DebugId { get; }
    /// <summary>True for a transport failure / timeout / unreadable 2xx: a write may have landed.</summary>
    public bool OutcomeUnknown { get; }

    /// <summary>The provider rejected the request itself (4xx other than auth/throttle).</summary>
    public bool IsRejection => ProviderStatus is >= 400 and < 500 and not 401 and not 403 and not 429 and not 408;
}

/// <summary>Application-level failure with the HTTP status to answer with.</summary>
public class PaymentException : Exception
{
    public PaymentException(HttpStatusCode status, string code, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
        Code = code;
    }

    public HttpStatusCode Status { get; }
    public string Code { get; }

    public static PaymentException NotFound(string what) => new(HttpStatusCode.NotFound, "not_found", $"{what} was not found.");
    public static PaymentException Conflict(string code, string message) => new(HttpStatusCode.Conflict, code, message);
    public static PaymentException BadRequest(string message) => new(HttpStatusCode.BadRequest, "bad_request", message);
    public static PaymentException Unprocessable(string code, string message) => new((HttpStatusCode)422, code, message);

    /// <summary>Maps a provider failure onto what the caller sees. Our credentials/quota are never the caller's fault.</summary>
    public static PaymentException FromPayPal(PayPalException ex, string action)
    {
        var detail = ex.Issue is null ? "" : $" ({ex.Issue})";
        var corr = ex.DebugId is null ? "" : $" [paypal debug id {ex.DebugId}]";
        if (ex.OutcomeUnknown)
            return new PaymentException(HttpStatusCode.GatewayTimeout, "paypal_outcome_unknown",
                $"PayPal did not confirm {action}; the outcome is unknown. Repeat the request to settle it.{corr}", ex);
        if (ex.IsRejection)
            return new PaymentException(HttpStatusCode.UnprocessableEntity, ex.Issue?.ToLowerInvariant() ?? "paypal_rejected",
                $"PayPal rejected {action}{detail}: {ex.Message}{corr}", ex);
        return new PaymentException(HttpStatusCode.BadGateway, "paypal_unavailable",
            $"PayPal is unavailable for {action}.{corr}", ex);
    }
}
