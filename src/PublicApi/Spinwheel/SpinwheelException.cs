using System;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// A call to Spinwheel did not succeed. <see cref="StatusCode"/> is Spinwheel's HTTP status,
/// or null when no answer came back (network failure, timeout) or the app is not configured.
/// </summary>
public class SpinwheelException : Exception
{
    public SpinwheelException(int? statusCode, string reason, string? code = null, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Reason = reason;
        Code = code;
    }

    public int? StatusCode { get; }

    /// <summary>Human-readable reason, taken from Spinwheel's error body when it gave one.</summary>
    public string Reason { get; }

    /// <summary>Spinwheel's short error code (status.desc / error.code), when present.</summary>
    public string? Code { get; }

    public bool IsNotFound => StatusCode == 404;
}
