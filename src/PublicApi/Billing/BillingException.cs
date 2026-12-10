using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An error the API reports to its caller as a 4xx/5xx with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    /// <summary>True when the write may or may not have reached Maxio (connection loss, timeout, 5xx, unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public static BillingException BadRequest(string m) => new(400, m);
    public static BillingException NotFound(string m) => new(404, m);
    public static BillingException Conflict(string m) => new(409, m);
}
