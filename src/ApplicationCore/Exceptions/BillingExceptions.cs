using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for failures of the subscription billing capability.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

public class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"No subscription plan with handle '{planHandle}' is available.")
    {
    }
}

/// <summary>
/// The billing system understood the request and refused it.
/// </summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count == 0 ? "The billing system rejected the request." : string.Join(" ", errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// The same request is already being processed by the billing system.
/// </summary>
public class SubscriptionInProgressException : BillingException
{
    public SubscriptionInProgressException(Exception? innerException = null)
        : base("This request is already being processed. Check your subscriptions before trying again.", innerException)
    {
    }
}

/// <summary>
/// The billing system could not be reached, failed, or asked us to slow down. The outcome of a write
/// that ends this way is unknown.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null,
        bool rateLimited = false, TimeSpan? retryAfter = null) : base(message, innerException)
    {
        RateLimited = rateLimited;
        RetryAfter = retryAfter;
    }

    public bool RateLimited { get; }
    public TimeSpan? RetryAfter { get; }
}

/// <summary>
/// Billing is missing settings, or the billing system does not accept them. The message is meant for
/// logs and operators, not for API clients.
/// </summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}
