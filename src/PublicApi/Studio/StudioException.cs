using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the studio integration cannot carry out; the middleware answers with <see cref="StatusCode"/> and the message.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    /// <summary>True when a write may have reached Mindbody although we got no usable answer.</summary>
    public bool OutcomeUnknown { get; }

    public StudioException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public static StudioException BadRequest(string m) => new(400, m);
    public static StudioException NotFound(string m) => new(404, m);
    public static StudioException Unprocessable(string m) => new(422, m);
}
