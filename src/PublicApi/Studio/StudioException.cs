using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the studio feature can't carry out. The exception middleware answers it with <see cref="StatusCode"/> and the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string? Code { get; }

    public StudioException(int statusCode, string reason, string? code = null, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>A write whose connection failed (or whose answer was unreadable): Mindbody may or may not have acted.</summary>
public class StudioOutcomeUnknownException : StudioException
{
    public StudioOutcomeUnknownException(Exception inner)
        : base(503, "The studio did not confirm the request in time; please try again.", "OutcomeUnknown", inner)
    {
    }
}
