using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The app cannot carry out a studio request; the middleware answers with <see cref="StatusCode"/> and the message as the reason.
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    /// <summary>The connection failed after a write may have reached the studio.</summary>
    public bool OutcomeUnknown { get; init; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
