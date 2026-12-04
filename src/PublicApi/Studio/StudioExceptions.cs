using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>An outcome the API reports to its caller as a specific HTTP status with a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public TimeSpan? RetryAfter { get; }

    public StudioException(int statusCode, string message, TimeSpan? retryAfter = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }
}

/// <summary>Mindbody answered and refused the call. Nothing was changed.</summary>
public sealed class StudioRefusedException : StudioException
{
    public StudioRefusedException(int statusCode, string message, Exception? inner = null)
        : base(statusCode, message, null, inner) { }
}

/// <summary>
/// A write whose connection failed (or whose answer could not be read): Mindbody may or may not have acted.
/// Always settled by the caller by re-reading Mindbody; never reported as a plain failure.
/// </summary>
public sealed class StudioUnknownOutcomeException : Exception
{
    public StudioUnknownOutcomeException(string message, Exception? inner = null) : base(message, inner) { }
}
