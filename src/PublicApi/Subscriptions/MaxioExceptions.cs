using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>An error returned by the Maxio Billing API.</summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string path, IReadOnlyList<string> errors)
        : base(BuildMessage(statusCode, path, errors))
    {
        StatusCode = statusCode;
        Path = path;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }
    public string Path { get; }
    public IReadOnlyList<string> Errors { get; }

    /// <summary>
    /// True for responses that indicate a request with the same uniqueness token or reference was already received.
    /// Duplicate prevention is documented at /about-the-api/duplicate-prevention.
    /// </summary>
    public bool IsDuplicate =>
        StatusCode == HttpStatusCode.Conflict ||
        Errors.Any(e => e.Contains("duplicate", StringComparison.OrdinalIgnoreCase));

    private static string BuildMessage(HttpStatusCode statusCode, string path, IReadOnlyList<string> errors)
    {
        var details = errors.Count == 0 ? "no error details returned" : string.Join("; ", errors);
        return $"Maxio Billing API request '{path}' failed with {(int)statusCode} {statusCode}: {details}";
    }
}

/// <summary>The requested plan is not part of the configured product family.</summary>
public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Plan '{planHandle}' is not available in the configured Maxio product family.")
    {
    }
}

/// <summary>The plan cannot be subscribed to without collecting a payment method.</summary>
public sealed class PaymentMethodRequiredException : Exception
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Plan '{planHandle}' requires a payment method; this integration does not collect payment details.")
    {
    }
}

/// <summary>Local configuration or catalog state is invalid.</summary>
public sealed class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}
