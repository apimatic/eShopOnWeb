using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A refusal or failure with the status the endpoint answers and a reason for the caller.</summary>
public class StudioException : Exception
{
    public StudioException(HttpStatusCode status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }

    public HttpStatusCode Status { get; }

    public static StudioException BadRequest(string m) => new(HttpStatusCode.BadRequest, m);
    public static StudioException NotFound(string m) => new(HttpStatusCode.NotFound, m);
    public static StudioException Conflict(string m) => new(HttpStatusCode.Conflict, m);
    public static StudioException Unavailable(string m, Exception? inner = null) => new(HttpStatusCode.ServiceUnavailable, m, inner);
}
