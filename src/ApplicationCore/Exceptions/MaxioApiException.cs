using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? responseBody = null)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors;
        ResponseBody = responseBody;
    }

    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string? ResponseBody { get; }

    private static string BuildMessage(int statusCode, IReadOnlyList<string> errors)
    {
        return errors.Count > 0
            ? string.Join("; ", errors)
            : $"Maxio API request failed with status code {statusCode}.";
    }
}
