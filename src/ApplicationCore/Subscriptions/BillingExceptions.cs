using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Base type for billing failures. Messages are safe to show to API callers.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

public class BillingNotConfiguredException : BillingException
{
    public BillingNotConfiguredException() : base("Subscription billing is not configured.")
    {
    }
}

/// <summary>
/// The billing system could not be reached or failed. For writes the outcome is unknown.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public TimeSpan? RetryAfter { get; }

    public BillingUnavailableException(TimeSpan? retryAfter = null, Exception? innerException = null)
        : base("The billing service is temporarily unavailable. Please try again.", innerException)
    {
        RetryAfter = retryAfter;
    }
}

/// <summary>
/// The billing system refused the request.
/// </summary>
public class BillingRejectedException : BillingException
{
    public IReadOnlyList<string> Errors { get; }

    public BillingRejectedException(params string[] errors) : base(string.Join(" ", errors))
    {
        Errors = errors;
    }
}

/// <summary>
/// The billing system already holds a record with the reference being written.
/// </summary>
public class DuplicateBillingReferenceException : BillingException
{
    public DuplicateBillingReferenceException() : base("A billing record with this reference already exists.")
    {
    }
}

public class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string planHandle) : base($"No subscription plan '{planHandle}' is available.")
    {
    }
}

public class SubscriptionInProgressException : BillingException
{
    public SubscriptionInProgressException()
        : base("Another subscription request for this account is being processed. Please try again shortly.")
    {
    }
}
