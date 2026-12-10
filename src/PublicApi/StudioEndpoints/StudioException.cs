using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A studio request the app cannot carry out; carries the HTTP status and a reason for the caller.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    /// <summary>True when a write may have been carried out by the studio even though we got no usable answer.</summary>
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
}
