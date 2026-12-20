using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// A non-success response from Maxio, including the error model defined by the spec
/// (<c>errors</c> as an array of messages or a map of field names to messages).
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(
        HttpStatusCode statusCode,
        string path,
        IReadOnlyList<string> errors,
        string responseBody)
        : base(BuildMessage(statusCode, path, errors))
    {
        StatusCode = statusCode;
        Path = path;
        Errors = errors;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }
    public string Path { get; }
    public IReadOnlyList<string> Errors { get; }
    public string ResponseBody { get; }

    private static string BuildMessage(HttpStatusCode statusCode, string path, IReadOnlyList<string> errors)
        => errors.Count == 0
            ? $"Maxio API request to {path} failed with status {(int)statusCode}."
            : $"Maxio API request to {path} failed with status {(int)statusCode}: {string.Join("; ", errors)}";
}
