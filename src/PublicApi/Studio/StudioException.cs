using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app cannot carry out a studio request. <see cref="StatusCode"/> is the HTTP status the endpoint answers with;
/// <see cref="OutcomeUnknown"/> is set when a write may nevertheless have reached the studio system.
/// </summary>
public class StudioException : Exception
{
    public StudioException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }
    public bool OutcomeUnknown { get; }
}
