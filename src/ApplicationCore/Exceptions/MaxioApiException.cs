using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class MaxioApiException : Exception
{
    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int statusCode, IEnumerable<string> errors, string? message = null)
        : base(BuildMessage(statusCode, errors, message))
    {
        StatusCode = statusCode;
        Errors = errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToArray();
    }

    public MaxioApiException(int statusCode, string error)
        : this(statusCode, new[] { error })
    {
    }

    private static string BuildMessage(int statusCode, IEnumerable<string> errors, string? message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            return message;
        }

        var details = errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToArray();
        return details.Length > 0
            ? $"Maxio API request failed with status {statusCode}: {string.Join("; ", details)}"
            : $"Maxio API request failed with status {statusCode}.";
    }
}
