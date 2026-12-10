using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A billing request the app cannot carry out. Carries the HTTP status to answer with and a caller-safe reason.</summary>
public class MaxioFailure : Exception
{
    public int StatusCode { get; }

    public MaxioFailure(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}
