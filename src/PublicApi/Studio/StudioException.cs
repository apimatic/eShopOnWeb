using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request. Becomes the HTTP status with the message as the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A write was sent but we cannot tell whether Mindbody acted on it (timeout, dropped connection, unreadable 2xx).</summary>
public class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(string message, Exception inner) : base(message, inner) { }
}
