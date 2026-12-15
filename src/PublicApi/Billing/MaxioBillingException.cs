using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// A caller-facing failure produced while carrying out a billing request.
/// </summary>
public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(int statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
