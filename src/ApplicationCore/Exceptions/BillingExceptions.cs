using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base type for failures of the subscription billing capability. Messages are safe to show to API callers:
/// they never contain credentials or raw provider payloads.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The requested plan is not offered (unknown, archived, or outside the configured catalog).</summary>
public sealed class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string plan)
        : base($"No subscription plan with {plan} is available.")
    {
    }
}

/// <summary>The billing system understood the request and refused it (a validation or business-rule failure).</summary>
public sealed class SubscriptionRejectedException : BillingException
{
    public SubscriptionRejectedException(IReadOnlyList<string> errors, Exception? innerException = null)
        : base("The billing system rejected the subscription request.", innerException)
    {
        Errors = errors;
    }

    /// <summary>The reasons given by the billing system.</summary>
    public IReadOnlyList<string> Errors { get; }
}

/// <summary>The billing system could not be reached or is temporarily failing; the call can be retried safely.</summary>
public sealed class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null, TimeSpan? retryAfter = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }
}

/// <summary>Subscription billing is not (correctly) configured on this deployment.</summary>
public sealed class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>The billing system answered in a way this integration does not accept (for example it refused our credentials).</summary>
public sealed class BillingProviderException : BillingException
{
    public BillingProviderException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
