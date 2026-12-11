using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Base type for every billing failure. <see cref="Exception.Message"/> is always caller-safe
/// (no SDK type names, URLs, credentials or personal data).
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }

    /// <summary>The HTTP status this failure is presented with at the API boundary.</summary>
    public abstract HttpStatusCode ResponseStatus { get; }
}

/// <summary>The caller asked for a plan the configured product family does not offer.</summary>
public sealed class PlanNotOfferedException : BillingException
{
    public PlanNotOfferedException(string planHandle)
        : base($"Plan '{planHandle}' is not offered.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }

    public override HttpStatusCode ResponseStatus => HttpStatusCode.BadRequest;
}

/// <summary>The billing provider refused the request for a business reason the caller can act on (HTTP 422 from Maxio).</summary>
public sealed class BillingRejectedException : BillingException
{
    public BillingRejectedException(string operation, HttpStatusCode providerStatus, IReadOnlyList<string> reasons, Exception innerException)
        : base(reasons.Count > 0
                ? $"The billing system rejected the request: {string.Join("; ", reasons)}"
                : "The billing system rejected the request.", innerException)
    {
        Operation = operation;
        ProviderStatus = providerStatus;
        Reasons = reasons;
    }

    public string Operation { get; }
    public HttpStatusCode ProviderStatus { get; }
    public IReadOnlyList<string> Reasons { get; }

    public override HttpStatusCode ResponseStatus => HttpStatusCode.UnprocessableEntity;
}

/// <summary>
/// The billing provider is unreachable, timed out, answered with a server error, refused our credentials
/// or quota, or answered something unreadable. Not the caller's fault; 502/503 at the boundary.
/// </summary>
public sealed class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string operation, string message, HttpStatusCode? providerStatus, Exception? innerException, bool retryable = true)
        : base(message, innerException)
    {
        Operation = operation;
        ProviderStatus = providerStatus;
        Retryable = retryable;
    }

    public string Operation { get; }
    public HttpStatusCode? ProviderStatus { get; }
    public bool Retryable { get; }

    public override HttpStatusCode ResponseStatus => Retryable ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway;
}

/// <summary>
/// A write may or may not have landed and the follow-up lookup could not settle it. Repeating the
/// same request is safe: it converges on whatever the provider holds.
/// </summary>
public sealed class BillingOutcomeUnknownException : BillingException
{
    public BillingOutcomeUnknownException(string operation, Exception writeFailure, Exception reFindFailure)
        : base("The billing system did not confirm the outcome of the request. Retry the same request; it will not create a duplicate.",
            new AggregateException(writeFailure, reFindFailure))
    {
        Operation = operation;
    }

    public string Operation { get; }

    public override HttpStatusCode ResponseStatus => HttpStatusCode.ServiceUnavailable;
}

/// <summary>The key this app uses for a billing record is held by a record that does not belong to the caller.</summary>
public sealed class BillingConflictException : BillingException
{
    public BillingConflictException(string message) : base(message)
    {
    }

    public override HttpStatusCode ResponseStatus => HttpStatusCode.Conflict;
}
