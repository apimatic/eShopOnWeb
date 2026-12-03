using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// A request the app cannot carry out. <see cref="Status"/> is the HTTP status the caller gets and
/// <see cref="Message"/> is the reason shown to them (never an SDK or framework message).
/// </summary>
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

/// <summary>A write whose connection failed after the studio may already have acted.</summary>
public sealed class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string reason, Exception? inner = null)
        : base(504, reason, "UnknownOutcome", inner)
    {
    }
}
