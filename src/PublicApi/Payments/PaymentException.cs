using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure to report to the caller. Messages are caller-safe: no card data, no SDK internals.</summary>
public class PaymentException : Exception
{
    public PaymentException(int httpStatus, string message, string? code = null, string? debugId = null,
        bool fromProvider = false, Exception? inner = null) : base(message, inner)
    {
        HttpStatus = httpStatus;
        Code = code;
        DebugId = debugId;
        FromProvider = fromProvider;
    }

    public int HttpStatus { get; }
    /// <summary>PayPal's error name / issue code when one was returned.</summary>
    public string? Code { get; }
    /// <summary>PayPal's debug id for support correlation.</summary>
    public string? DebugId { get; }
    /// <summary>True when the failure came from the PayPal call (refusal or unknown outcome), so a re-read is warranted.</summary>
    public bool FromProvider { get; }
}
