using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the studio integration cannot carry out; becomes a status code plus a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
    public static StudioException Unprocessable(string reason) => new(422, reason);
}

/// <summary>A Mindbody write that failed; <see cref="Ambiguous"/> means it may still have been carried out.</summary>
public sealed class StudioWriteException : StudioException
{
    public bool Ambiguous { get; }

    public StudioWriteException(int statusCode, string reason, bool ambiguous, Exception? inner = null)
        : base(statusCode, reason, inner)
    {
        Ambiguous = ambiguous;
    }
}
