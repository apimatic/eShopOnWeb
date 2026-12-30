using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The single failure type the billing integration raises. <see cref="StatusCode"/> is the status the
/// PublicApi caller receives; <see cref="Message"/> is caller-safe (never an SDK type name, URL or secret).
/// </summary>
public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(int statusCode, string message, IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public int StatusCode { get; }

    /// <summary>Provider validation messages meant for the shopper (e.g. Maxio's <c>errors</c> list), if any.</summary>
    public IReadOnlyList<string> Errors { get; }

    public static SubscriptionBillingException BadRequest(string message) => new(400, message);
    public static SubscriptionBillingException NotFound(string message) => new(404, message);
    public static SubscriptionBillingException Conflict(string message) => new(409, message);
    public static SubscriptionBillingException Unavailable(string message, Exception? inner = null) => new(503, message, null, inner);
}
