using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// The app cannot carry out the request. Carries the HTTP status and a caller-safe reason;
/// <see cref="Middleware.ExceptionMiddleware"/> turns it into the response.
/// </summary>
public class MaxioApiException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may or may not have landed at Maxio and could not be settled.</summary>
    public bool OutcomeUnknown { get; init; }

    public MaxioApiException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }

    public static MaxioApiException NotFound(string what) => new((int)HttpStatusCode.NotFound, what);
    public static MaxioApiException Conflict(string reason) => new((int)HttpStatusCode.Conflict, reason);
    public static MaxioApiException Invalid(string reason) => new((int)HttpStatusCode.UnprocessableEntity, reason);
    public static MaxioApiException BadRequest(string reason) => new((int)HttpStatusCode.BadRequest, reason);
    public static MaxioApiException Upstream(string reason, Exception? inner = null) => new((int)HttpStatusCode.BadGateway, reason, inner);
}
