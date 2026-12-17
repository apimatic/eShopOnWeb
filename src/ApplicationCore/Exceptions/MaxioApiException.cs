using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class MaxioApiException : Exception
{
    public int UpstreamStatusCode { get; }

    public MaxioApiException(int upstreamStatusCode, string message) : base(message)
    {
        UpstreamStatusCode = upstreamStatusCode;
    }
}
