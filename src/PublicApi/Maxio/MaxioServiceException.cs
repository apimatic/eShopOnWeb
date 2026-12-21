using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public enum MaxioFailureKind
{
    PlanNotFound,
    InvalidRequest,      // Maxio rejected the caller's request (422)
    InProgress,          // same subscribe is already running
    Unknown,             // write may have landed; outcome not yet settled
    Unavailable,         // our credentials / quota / Maxio 5xx / connection
    Timeout,
    UserNotFound
}

/// <summary>Caller-safe failure; message never carries SDK or framework text.</summary>
public class MaxioServiceException : Exception
{
    public MaxioFailureKind Kind { get; }
    public int? UpstreamStatus { get; }

    public MaxioServiceException(MaxioFailureKind kind, string message, int? upstreamStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        UpstreamStatus = upstreamStatus;
    }
}
