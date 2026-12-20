using System.Net;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>A non-success response from Maxio. Never contains credentials or raw card data.</summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? requestPath)
        : base($"Maxio API request failed with {(int)statusCode} ({statusCode}){FormatErrors(errors)}")
    {
        StatusCode = statusCode;
        Errors = errors;
        RequestPath = requestPath;
    }

    public HttpStatusCode StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string? RequestPath { get; }

    private static string FormatErrors(IReadOnlyList<string> errors) =>
        errors.Count == 0 ? string.Empty : $": {string.Join("; ", errors)}";
}

/// <summary>409 from Maxio's uniqueness-token duplicate prevention.</summary>
public sealed class MaxioDuplicateSubmissionException : MaxioApiException
{
    public MaxioDuplicateSubmissionException(string? requestPath)
        : base(HttpStatusCode.Conflict, new[] { "DuplicatePrevention::DuplicateSubmissionError" }, requestPath)
    {
    }
}

/// <summary>The requested plan handle does not exist in the configured product family.</summary>
public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found in the configured Maxio product family.")
    {
    }
}
