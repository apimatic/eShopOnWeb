using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The app cannot carry out a request: surfaces as a 4xx/5xx status with a reason (see ExceptionMiddleware).
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>The status Maxio answered with, when this was a Maxio refusal.</summary>
    public int? MaxioStatus { get; }

    public BillingException(int statusCode, string message, int? maxioStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        MaxioStatus = maxioStatus;
    }
}
