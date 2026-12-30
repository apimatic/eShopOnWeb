using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The single failure type the billing layer raises. <see cref="StatusCode"/> is the HTTP status the caller receives
/// and <see cref="Exception.Message"/> is caller-safe (never an SDK message, URL or credential).
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(int statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    public static BillingException BadRequest(string message) => new(400, message);
    public static BillingException Unauthorized(string message) => new(401, message);
    public static BillingException NotFound(string message, Exception? inner = null) => new(404, message, inner);
    public static BillingException Conflict(string message) => new(409, message);
    public static BillingException Rejected(string message, Exception? inner = null) => new(422, message, inner);
    public static BillingException ProviderError(string message, Exception? inner = null) => new(502, message, inner);
    public static BillingException Unavailable(string message, Exception? inner = null) => new(503, message, inner);
    public static BillingException Timeout(string message, Exception? inner = null) => new(504, message, inner);
}
