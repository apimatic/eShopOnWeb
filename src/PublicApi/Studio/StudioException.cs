using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out; carries the HTTP status and a caller-safe reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public int? RetryAfterSeconds { get; init; }

    public StudioException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}

/// <summary>A write whose outcome at Mindbody is not known (connection dropped, timeout, unreadable 2xx, 5xx).</summary>
public sealed class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string message, Exception? inner = null) : base(504, message, inner) { }
}
