using System;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>A payment failure carrying a caller-safe message and the HTTP status it should surface as.</summary>
public class PaymentException : Exception
{
    public int HttpStatus { get; }
    public string Code { get; }

    public PaymentException(int httpStatus, string code, string message, Exception? inner = null) : base(message, inner)
    {
        HttpStatus = httpStatus;
        Code = code;
    }
}

/// <summary>PayPal answered and refused the request.</summary>
public class PayPalRejectedException : PaymentException
{
    public int ProviderStatus { get; }
    public string? Issue { get; }
    public string? DebugId { get; }

    public PayPalRejectedException(int providerStatus, string? issue, string message, string? debugId, Exception? inner = null)
        : base(MapStatus(providerStatus), issue ?? "PAYPAL_REJECTED", message, inner)
    {
        ProviderStatus = providerStatus;
        Issue = issue;
        DebugId = debugId;
    }

    // 401/403 are OUR credentials/permissions: not the caller's fault.
    private static int MapStatus(int s) => s switch
    {
        401 or 403 => 502,
        404 => 404,
        409 => 409,
        400 or 422 => 422,
        429 => 503,
        >= 400 and < 500 => 422,
        _ => 502,
    };
}

/// <summary>The call may or may not have reached PayPal. Safe to repeat the same request.</summary>
public class PayPalUnknownOutcomeException : PaymentException
{
    public PayPalUnknownOutcomeException(string message, Exception? inner = null)
        : base(503, "PAYPAL_OUTCOME_UNKNOWN", message, inner) { }
}

/// <summary>The shopper must approve in a browser (3DS / payer action). This integration does not build that round trip.</summary>
public class PayerActionRequiredException : PaymentException
{
    public PayerActionRequiredException(string message)
        : base(409, "PAYER_ACTION_REQUIRED", message) { }
}
