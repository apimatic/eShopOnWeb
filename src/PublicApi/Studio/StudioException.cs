using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out; carries the HTTP status and the reason shown to the caller.</summary>
public class StudioException : Exception
{
    public int Status { get; }

    /// <summary>True when a write may have reached Mindbody although no usable answer came back.</summary>
    public bool OutcomeUnknown { get; }

    public StudioException(int status, string reason, bool outcomeUnknown = false, Exception? inner = null)
        : base(reason, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
    public static StudioException Unprocessable(string reason) => new(422, reason);
}
