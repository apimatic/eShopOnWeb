using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Raised when the Maxio Advanced Billing integration cannot complete an operation.
/// <see cref="StatusCode"/> is the HTTP status the API should surface to the caller:
/// provider rejections of the caller's own request keep their 4xx status, while
/// credential, transport and provider-side failures map to 5xx. The message is always
/// caller-safe — it never carries SDK internals or credential material.
/// </summary>
public class MaxioProviderException : Exception
{
    public int StatusCode { get; }

    public MaxioProviderException(int statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }
}