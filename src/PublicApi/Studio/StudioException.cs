using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request. <see cref="StatusCode"/> is what the endpoint answers.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string? ProviderCode { get; }

    public StudioException(int statusCode, string message, string? providerCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ProviderCode = providerCode;
    }
}

/// <summary>A Mindbody write whose connection failed (or that answered 5xx): it may still have been applied.</summary>
public class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string message, Exception? inner = null)
        : base(504, message, null, inner) { }
}
