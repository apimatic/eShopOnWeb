using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public enum StudioFailure
{
    /// <summary>The app refused the request before any write reached the studio.</summary>
    Refused,
    /// <summary>The studio definitively refused the call: nothing was written.</summary>
    ProviderRefused,
    /// <summary>The call may or may not have been carried out (timeout, dropped connection, unreadable 2xx).</summary>
    UnknownOutcome,
    /// <summary>The studio could not be reached or is misconfigured; nothing was written.</summary>
    Unavailable,
}

/// <summary>An expected failure that is answered with a 4xx status and a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public StudioFailure Failure { get; }

    public StudioException(int statusCode, string message, StudioFailure failure = StudioFailure.Refused, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Failure = failure;
    }

    public static StudioException BadRequest(string message) => new(400, message);
    public static StudioException NotFound(string message) => new(404, message);
    public static StudioException Conflict(string message) => new(409, message);
    public static StudioException Unprocessable(string message) => new(422, message);
}
