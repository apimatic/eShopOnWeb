using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(
        int statusCode,
        IReadOnlyList<string> errors,
        string? rawBody = null,
        Exception? innerException = null)
        : base($"Maxio API request failed with status {statusCode}.", innerException)
    {
        StatusCode = statusCode;
        Errors = errors;
        RawBody = rawBody;
    }

    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string? RawBody { get; }
}
