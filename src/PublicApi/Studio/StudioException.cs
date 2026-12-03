using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request: answered as StatusCode with the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A Mindbody write whose result is not known (connection failed or the answer was unreadable).</summary>
public class StudioOutcomeUnknownException : StudioException
{
    public StudioOutcomeUnknownException(string message, Exception? inner = null) : base(504, message, inner) { }
}
