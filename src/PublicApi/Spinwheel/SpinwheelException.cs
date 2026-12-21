using System;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Spinwheel could not carry out a call: it answered with an error status, or it could not be reached.
/// </summary>
public class SpinwheelException : Exception
{
    public SpinwheelException(int? statusCode, string reason, TimeSpan? retryAfter = null, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Reason = reason;
        RetryAfter = retryAfter;
    }

    /// <summary>The HTTP status Spinwheel answered with; null when Spinwheel could not be reached or timed out.</summary>
    public int? StatusCode { get; }

    /// <summary>Spinwheel's own explanation, or ours when Spinwheel gave none.</summary>
    public string Reason { get; }

    public TimeSpan? RetryAfter { get; }

    public bool IsNotFound => StatusCode == 404;

    /// <summary>Spinwheel rejected the request itself (as opposed to failing or being unreachable).</summary>
    public bool IsRejection => StatusCode is 400 or 404 or 409 or 422;
}
