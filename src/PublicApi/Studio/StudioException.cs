using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the application cannot carry out; carries the HTTP status and a reason for the caller.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public string? Code { get; }

    public StudioException(int status, string reason, string? code = null, Exception? inner = null)
        : base(reason, inner)
    {
        Status = status;
        Code = code;
    }
}

/// <summary>A write whose connection failed: Mindbody may or may not have acted.</summary>
public class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(Exception inner)
        : base(503, "The studio did not answer in time; the outcome is not known yet. Please retry.", "OutcomeUnknown", inner) { }
}
