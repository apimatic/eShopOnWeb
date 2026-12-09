using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app cannot carry out a request. Mapped by <see cref="Middleware.ExceptionMiddleware"/> to its
/// status with the message as the reason.
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may have reached Mindbody although we have no answer.</summary>
    public bool OutcomeUnknown { get; }

    public StudioException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}
