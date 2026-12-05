using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app cannot carry out a request: <see cref="StatusCode"/> is the 4xx/5xx the caller gets and
/// <see cref="Message"/> the reason. <see cref="OutcomeUnknown"/> is set when a write may have reached Mindbody.
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public bool OutcomeUnknown { get; }

    public StudioException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}
