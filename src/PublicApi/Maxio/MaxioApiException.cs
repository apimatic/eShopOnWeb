using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// An error returned by the Maxio Advanced Billing API.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors)
        : base(string.Join(" ", errors))
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>
    /// Maxio rejects duplicate values on reference fields with a 422. Those responses are
    /// treated as an idempotency signal and re-read rather than surfaced as an error.
    /// </summary>
    public bool IsDuplicateReference =>
        Errors.Any(e => e.Contains("must be unique", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The configured Maxio catalog does not contain the requested subscription plan.
/// </summary>
public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"The subscription plan '{planHandle}' is not available.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

/// <summary>
/// The configured Maxio product family could not be found.
/// </summary>
public sealed class MaxioCatalogException : Exception
{
    public MaxioCatalogException(string message) : base(message)
    {
    }
}
