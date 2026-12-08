using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The app cannot carry out a request. <see cref="StatusCode"/> is the HTTP status the endpoint answers with
/// and the message is the reason given to the caller.
/// </summary>
public class MaxioFailure : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may have reached Maxio although the call failed (connection lost, unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }

    public MaxioFailure(int statusCode, string reason, bool outcomeUnknown = false, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public static MaxioFailure BadRequest(string reason) => new(400, reason);
    public static MaxioFailure NotFound(string reason) => new(404, reason);
    public static MaxioFailure Conflict(string reason) => new(409, reason);
}
