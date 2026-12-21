using System;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// A failure the debt-manager endpoints can turn into a 4xx/5xx answer with a reason.
/// <para>
/// <see cref="StatusCode"/> is the caller-facing HTTP status the endpoint should return;
/// <see cref="Reason"/> is a caller-safe message (never an SDK exception's raw text).
/// </para>
/// </summary>
public sealed class SpinwheelException : Exception
{
    public SpinwheelException(int statusCode, string reason, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Reason = reason;
    }

    /// <summary>The caller-facing HTTP status code.</summary>
    public int StatusCode { get; }

    /// <summary>A caller-safe reason.</summary>
    public string Reason { get; }
}
