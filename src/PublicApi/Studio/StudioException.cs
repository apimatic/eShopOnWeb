using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request; surfaces as a 4xx (or 503) with the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A write was sent but its result is unknown (timeout, dropped connection, unreadable 2xx).</summary>
public class StudioUnknownOutcomeException : Exception
{
    public StudioUnknownOutcomeException(Exception inner) : base("The studio did not confirm the request.", inner) { }
}
