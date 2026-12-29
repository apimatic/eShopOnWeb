using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Caller-safe failure produced at the Maxio boundary; carries the HTTP status the endpoint should answer with.</summary>
public class MaxioServiceException : Exception
{
    public int StatusCode { get; }

    public MaxioServiceException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
