using System;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>
/// Raised when a Spinwheel call returns a non-success response or cannot be completed.
/// Carries the upstream HTTP status (when there was a response) and a human-readable reason
/// extracted from Spinwheel's error envelope.
/// </summary>
public class SpinwheelException : Exception
{
    /// <summary>The HTTP status code returned by Spinwheel, or null for transport failures/timeouts.</summary>
    public int? UpstreamStatusCode { get; }

    /// <summary>True when the failure was a timeout or network error rather than an HTTP response.</summary>
    public bool IsTransport { get; }

    public SpinwheelException(string reason, int? upstreamStatusCode = null, bool isTransport = false, Exception? inner = null)
        : base(reason, inner)
    {
        UpstreamStatusCode = upstreamStatusCode;
        IsTransport = isTransport;
    }
}
