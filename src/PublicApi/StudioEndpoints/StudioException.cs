using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a studio request: the middleware answers with <see cref="StatusCode"/> and the message as the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    /// <summary>The studio's own error code, when the refusal came from the studio.</summary>
    public string? Code { get; }

    public StudioException(int statusCode, string message, string? code = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>A write may or may not have been carried out (timeout, dropped connection, studio 5xx, unreadable 2xx).</summary>
public sealed class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(int statusCode, string message, Exception? inner = null)
        : base(statusCode, message, null, inner)
    {
    }
}
