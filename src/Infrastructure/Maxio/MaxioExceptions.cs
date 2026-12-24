using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio integration is missing required configuration.
/// </summary>
public sealed class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// Represents a non-successful response returned by the Maxio Billing API.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? operation)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors;
        Operation = operation;
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public string? Operation { get; }

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors)
    {
        var detail = errors.Count == 0 ? "No error details were returned." : string.Join(" ", errors);
        return $"Maxio request failed with HTTP {(int)statusCode} ({statusCode}). {detail}";
    }
}

/// <summary>
/// Thrown when a requested plan handle does not exist in the configured product family.
/// </summary>
public sealed class MaxioPlanNotFoundException : Exception
{
    public MaxioPlanNotFoundException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when the selected plan requires a payment method, which this integration
/// intentionally does not collect.
/// </summary>
public sealed class MaxioPlanRequiresPaymentMethodException : Exception
{
    public MaxioPlanRequiresPaymentMethodException(string message) : base(message)
    {
    }
}