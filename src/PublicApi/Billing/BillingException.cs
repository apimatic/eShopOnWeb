using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app (or Maxio) cannot carry out a request. <see cref="StatusCode"/> is what the caller is told.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may or may not have reached Maxio (no usable answer).</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public static BillingException NotFound(string message) => new(404, message);
    public static BillingException BadRequest(string message) => new(400, message);
    public static BillingException Conflict(string message) => new(409, message);
}
