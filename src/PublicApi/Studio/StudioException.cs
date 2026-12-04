using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out a request: answered with <see cref="Status"/> and <see cref="Exception.Message"/> as the reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }

    /// <summary>
    /// True when a write may have reached Mindbody although we have no answer (connection failure, timeout,
    /// unreadable success body, 5xx). The caller must settle the outcome by re-reading Mindbody.
    /// </summary>
    public bool UnknownOutcome { get; init; }

    public StudioException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
}
