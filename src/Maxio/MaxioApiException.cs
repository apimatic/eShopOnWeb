using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.Maxio;

/// <summary>
/// Raised when the Maxio API returns a non-success status code.
/// Carries the HTTP status and the flattened error messages from the
/// Maxio error response body (spec: components/schemas/errors/*).
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public override string Message
    {
        get
        {
            var baseMessage = base.Message;
            return Errors.Count > 0
                ? $"{baseMessage} Maxio errors: {string.Join("; ", Errors)}"
                : baseMessage;
        }
    }
}

/// <summary>
/// Raised when the requested plan is not one of the subscribable plans offered by the
/// configured Maxio product family.
/// </summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string productHandle)
        : base($"Subscription plan '{productHandle}' was not found in the configured Maxio product family.")
    {
        ProductHandle = productHandle;
    }

    public string ProductHandle { get; }
}