using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>
/// A PayPal-side failure translated into something safe to show a caller.
/// <see cref="Unknown"/> is set when the write may still have landed (connection / timeout / unreadable 2xx).
/// </summary>
public class PayPalGatewayException : Exception
{
    public PayPalGatewayException(string message, HttpStatusCode status, bool unknown = false, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Unknown = unknown;
        DebugId = debugId;
    }

    public HttpStatusCode Status { get; }
    public bool Unknown { get; }
    public string? DebugId { get; }
}

/// <summary>A business-rule refusal (wrong state, not owner, over-refund...). Maps to a 4xx.</summary>
public class PaymentRuleException : Exception
{
    public PaymentRuleException(HttpStatusCode status, string message) : base(message) => Status = status;
    public HttpStatusCode Status { get; }
}
