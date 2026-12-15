using System;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// A failure that the billing endpoints translate into an HTTP status with a reason.
/// </summary>
public class MaxioBillingException : Exception
{
    public MaxioBillingException(int statusCode, string reason, Exception? innerException = null)
        : base(reason, innerException)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    public static MaxioBillingException BadRequest(string reason) => new(400, reason);

    public static MaxioBillingException NotFound(string reason) => new(404, reason);
}
