using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// A failure the subscription endpoints can safely report to the caller with a 4xx/5xx status
/// and a reason. It carries no SDK type names or request URLs.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(int statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
