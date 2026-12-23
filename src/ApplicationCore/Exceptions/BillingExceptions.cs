using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base type for every failure raised by the subscription billing capability. The message of a
/// <see cref="BillingException"/> is always safe to show to an API caller: it never contains
/// credentials, URLs or raw billing-system payloads.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The billing integration has not been configured (missing credentials, site or catalog).
/// </summary>
public sealed class BillingNotConfiguredException : BillingException
{
    public BillingNotConfiguredException(string message) : base(message)
    {
    }
}

/// <summary>
/// The billing system could not be reached, timed out, is throttling us or reported a server
/// error. The outcome of a write that raised this is UNKNOWN - it may or may not have been applied.
/// </summary>
public sealed class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }

    /// <summary>How long the caller should wait before trying again, when known.</summary>
    public TimeSpan? RetryAfter { get; }
}

/// <summary>
/// The billing system understood the request and refused it (validation failure, plan that
/// cannot be purchased without a payment method, blocked account, ...).
/// </summary>
public sealed class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(BuildMessage(errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }

    private static string BuildMessage(IReadOnlyList<string> errors) =>
        errors.Count == 0
            ? "The billing system rejected the request."
            : "The billing system rejected the request: " + string.Join(" ", errors.Select(e => e.Trim()));
}

/// <summary>
/// The billing system recognised the request as a duplicate of one it received moments ago.
/// The outcome of that earlier request is not known from this response alone.
/// </summary>
public sealed class DuplicateBillingRequestException : BillingException
{
    public DuplicateBillingRequestException()
        : base("The billing system has already received this request.")
    {
    }
}

/// <summary>
/// The billing system answered in a way the integration cannot work with (rejected credentials,
/// unexpected status code, unreadable payload). This is an operator problem, not a caller problem.
/// </summary>
public sealed class BillingGatewayException : BillingException
{
    public BillingGatewayException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The requested plan does not exist in the catalog offered by this store.
/// </summary>
public sealed class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

/// <summary>
/// An identical subscribe request is still being processed, so its result cannot be returned yet.
/// </summary>
public sealed class SubscriptionInProgressException : BillingException
{
    public SubscriptionInProgressException(string planHandle)
        : base($"A subscription to plan '{planHandle}' is already being processed for this account. " +
               "Check your subscriptions in a moment before trying again.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}
