using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out a studio request; carries the HTTP status and the reason shown to the caller.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string message) => new((int)HttpStatusCode.BadRequest, message);
    public static StudioException NotFound(string message) => new((int)HttpStatusCode.NotFound, message);
    public static StudioException Conflict(string message) => new((int)HttpStatusCode.Conflict, message);
    public static StudioException Unprocessable(string message) => new(422, message);
}

/// <summary>A Mindbody write whose connection failed after the provider may have acted.</summary>
public sealed class StudioOutcomeUnknownException : StudioException
{
    public StudioOutcomeUnknownException(Exception inner)
        : base((int)HttpStatusCode.GatewayTimeout, "The studio did not confirm the request in time; its outcome is unknown. Please check your bookings.", inner)
    {
    }
}
