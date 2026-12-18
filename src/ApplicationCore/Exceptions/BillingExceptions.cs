using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class BillingRequestException : Exception
{
    public int StatusCode { get; }

    public BillingRequestException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

public class MaxioApiException : Exception
{
    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int statusCode, IEnumerable<string> errors, Exception? innerException = null)
        : base(BuildMessage(statusCode, errors), innerException)
    {
        StatusCode = statusCode;
        Errors = errors.ToList();
    }

    private static string BuildMessage(int statusCode, IEnumerable<string> errors)
    {
        var joined = string.Join("; ", errors.Where(e => !string.IsNullOrWhiteSpace(e)));
        return string.IsNullOrWhiteSpace(joined)
            ? $"Maxio API request failed with status code {statusCode}."
            : $"Maxio API request failed with status code {statusCode}: {joined}";
    }
}
