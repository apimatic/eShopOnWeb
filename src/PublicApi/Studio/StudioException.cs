using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request; the status and reason go back to the caller.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner) => StatusCode = statusCode;
}

/// <summary>A write was sent but its answer was lost: Mindbody may or may not have acted.</summary>
public sealed class StudioOutcomeUnknownException : StudioException
{
    public StudioOutcomeUnknownException(Exception inner)
        : base(503, "The studio did not confirm the request; its outcome is still being settled. Please retry shortly.", inner) { }
}
