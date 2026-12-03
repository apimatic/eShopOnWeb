using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The app can't carry out a request: carries the 4xx/5xx status and a reason for the caller.
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    /// <summary>
    /// True when a write may or may not have reached the studio (timeout, dropped connection,
    /// 5xx, unreadable answer): the caller must settle it by re-reading before it answers.
    /// </summary>
    public bool OutcomeUnknown { get; }

    public StudioException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}
