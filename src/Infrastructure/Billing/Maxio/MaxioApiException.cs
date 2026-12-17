using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public class MaxioApiException : Exception
{
    public MaxioApiException(string message, int? upstreamStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        UpstreamStatusCode = upstreamStatusCode;
    }

    public int? UpstreamStatusCode { get; }
}
