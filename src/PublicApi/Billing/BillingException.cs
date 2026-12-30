using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The single failure type the billing layer raises. <see cref="StatusCode"/> is the status the API
/// caller should get and <see cref="Exception.Message"/> is caller-safe (never an SDK type name, URL or
/// raw provider body); the SDK exception, when there is one, is kept as <see cref="Exception.InnerException"/>
/// for logs only.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(int statusCode, string message, IReadOnlyList<string>? details = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Details = details ?? Array.Empty<string>();
    }

    public int StatusCode { get; }

    /// <summary>Provider validation messages a caller can act on (e.g. a 422 reason). Empty otherwise.</summary>
    public IReadOnlyList<string> Details { get; }

    public static BillingException NotFound(string message) => new(404, message);
    public static BillingException BadRequest(string message) => new(400, message);
    public static BillingException Conflict(string message) => new(409, message);
}
