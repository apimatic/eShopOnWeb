using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out: becomes a 4xx (or 5xx for upstream trouble) with a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A write whose outcome is not known yet (connection dropped); the claim stays pending.</summary>
public class StudioOutcomeUnknownException : StudioException
{
    public StudioOutcomeUnknownException(string message, Exception? inner = null) : base(504, message, inner) { }
}
