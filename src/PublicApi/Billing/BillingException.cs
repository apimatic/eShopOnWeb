using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one failure type the billing layer raises. <see cref="StatusCode"/> is the status the PublicApi caller
/// receives; <see cref="Message"/> is caller-safe (never an SDK message, URL or credential).
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(int statusCode, string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }

    /// <summary>Stable machine-readable code, e.g. <c>unknown_plan</c>, <c>outcome_unknown</c>.</summary>
    public string Code { get; }

    public static BillingException BadRequest(string code, string message) => new(400, code, message);
    public static BillingException NotFound(string code, string message) => new(404, code, message);
    public static BillingException Conflict(string code, string message) => new(409, code, message);
}
