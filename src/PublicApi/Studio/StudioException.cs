using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app can't carry out a request: carries the status the endpoint answers with, and the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A Mindbody write whose connection failed after it may have been acted upon.</summary>
public class MindbodyUnknownOutcomeException : Exception
{
    public MindbodyUnknownOutcomeException(string message, Exception inner) : base(message, inner) { }
}
