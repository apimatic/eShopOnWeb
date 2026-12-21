using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// An error returned by the Maxio Advanced Billing API. Error details are parsed from the
/// error models in the spec (<c>errors</c> can be a string array or a keyed object).
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(string operation, HttpStatusCode statusCode, IReadOnlyList<string> errors)
        : base(BuildMessage(operation, statusCode, errors))
    {
        Operation = operation;
        StatusCode = statusCode;
        Errors = errors;
    }

    public string Operation { get; }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    private static string BuildMessage(string operation, HttpStatusCode statusCode, IReadOnlyList<string> errors)
    {
        var detail = errors.Count == 0 ? string.Empty : $": {string.Join("; ", errors)}";
        return $"Maxio API {operation} failed with {(int)statusCode} {statusCode}{detail}";
    }
}
