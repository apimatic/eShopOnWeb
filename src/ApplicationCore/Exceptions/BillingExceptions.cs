using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>Base type for billing failures. Messages are safe to return to API callers.</summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The billing integration is missing or has invalid settings.</summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// The billing system could not be reached or did not answer reliably. For a write, the outcome may be unknown.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }
}

/// <summary>The billing system refused a request we consider a fault on our side (e.g. bad credentials).</summary>
public class BillingProviderException : BillingException
{
    public BillingProviderException(string message) : base(message)
    {
    }
}

/// <summary>The billing system understood the request and rejected it for a business reason.</summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>A record with the same unique reference already exists in the billing system.</summary>
public class BillingReferenceTakenException : BillingException
{
    public BillingReferenceTakenException(string reference)
        : base("A matching billing record is already being created. Please check your subscriptions and try again.")
    {
        Reference = reference;
    }

    public string Reference { get; }
}

public class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"No subscription plan with handle '{planHandle}' is available.")
    {
    }
}
