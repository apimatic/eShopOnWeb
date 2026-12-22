using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// A non-success response from the Maxio API. Maxio reports validation problems as
/// <c>422 Unprocessable Entity</c> with an <c>errors</c> array, duplicate submissions as
/// <c>409 Conflict</c>, and unknown resources as <c>404</c>.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string? method, string? path, IReadOnlyList<string> errors)
        : base(BuildMessage(statusCode, method, path, errors))
    {
        StatusCode = statusCode;
        Method = method;
        Path = path;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }

    public string? Method { get; }

    public string? Path { get; }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>Maxio rejected the request as a duplicate submission (an already-used uniqueness token).</summary>
    public bool IsDuplicateSubmission => StatusCode == HttpStatusCode.Conflict;

    /// <summary>Maxio rejected the request's contents — for example a customer reference already taken.</summary>
    public bool IsValidationFailure => StatusCode == HttpStatusCode.UnprocessableEntity;

    /// <summary>Maxio could not find the addressed resource.</summary>
    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;

    private static string BuildMessage(HttpStatusCode statusCode, string? method, string? path, IReadOnlyList<string> errors)
    {
        var detail = errors.Count > 0 ? string.Join("; ", errors) : statusCode.ToString();
        return $"Maxio API {(method ?? "?")} {path ?? "?"} failed with {(int)statusCode}: {detail}";
    }
}