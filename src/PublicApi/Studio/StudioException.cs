using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>An expected refusal: carries the HTTP status and the reason the endpoint answers with.</summary>
public class StudioException : Exception
{
    public StudioException(HttpStatusCode status, string reason, bool outcomeUnknown = false, Exception? inner = null)
        : base(reason, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }

    public HttpStatusCode Status { get; }

    /// <summary>True when a write may have reached Mindbody although no usable answer came back.</summary>
    public bool OutcomeUnknown { get; }

    public static StudioException BadRequest(string reason) => new(HttpStatusCode.BadRequest, reason);
    public static StudioException NotFound(string reason) => new(HttpStatusCode.NotFound, reason);
    public static StudioException Conflict(string reason) => new(HttpStatusCode.Conflict, reason);
    public static StudioException Unprocessable(string reason) => new((HttpStatusCode)422, reason);
}
