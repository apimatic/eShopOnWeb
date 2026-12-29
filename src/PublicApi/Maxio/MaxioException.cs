using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public enum MaxioFailure
{
    /// <summary>Caller's request is invalid (bad plan handle...).</summary>
    BadRequest,
    NotFound,
    /// <summary>Request conflicts with current state.</summary>
    Conflict,
    /// <summary>Maxio refused the request (4xx the caller can act on).</summary>
    Refused,
    /// <summary>Maxio / transport failure; the write outcome is not known to have failed.</summary>
    Unavailable,
    /// <summary>A write may have been applied but could not be confirmed.</summary>
    UnknownOutcome,
    Timeout,
}

/// <summary>The only exception type leaving the Maxio layer; carries a caller-safe message.</summary>
public class MaxioException : Exception
{
    public MaxioFailure Failure { get; }

    /// <summary>HTTP status Maxio answered with, when it answered.</summary>
    public int? UpstreamStatus { get; }

    public MaxioException(MaxioFailure failure, string message, Exception? inner = null, int? upstreamStatus = null) : base(message, inner)
    {
        Failure = failure;
        UpstreamStatus = upstreamStatus;
    }
}
