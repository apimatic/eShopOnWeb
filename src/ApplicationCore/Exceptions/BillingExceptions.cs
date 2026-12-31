using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for subscription billing failures. Messages are safe to return to API callers.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>Required billing settings are missing or invalid.</summary>
public class BillingNotConfiguredException : BillingException
{
    public BillingNotConfiguredException() : base("Subscription billing is not configured.")
    {
    }
}

/// <summary>
/// The billing system could not be reached or did not answer conclusively.
/// A write that ends this way may or may not have been applied.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(Exception? innerException = null)
        : base("The billing system is temporarily unavailable. Please try again shortly.", innerException)
    {
    }
}

/// <summary>The billing system refused the integration itself (credentials, site or catalog set-up).</summary>
public class BillingGatewayException : BillingException
{
    public BillingGatewayException(Exception? innerException = null)
        : base("The billing system could not process the request.", innerException)
    {
    }
}

/// <summary>The billing system validated the request and rejected it.</summary>
public class BillingRequestRejectedException : BillingException
{
    public BillingRequestRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count == 0
            ? "The billing system rejected the request."
            : "The billing system rejected the request: " + string.Join(" ", errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

public class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"No subscription plan with handle '{planHandle}' is available.")
    {
    }
}

public class PaymentMethodRequiredException : BillingException
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Plan '{planHandle}' requires a payment method, which cannot be collected here.")
    {
    }
}

public class SubscriptionConflictException : BillingException
{
    public SubscriptionConflictException()
        : base("A subscription request for this plan is already being processed. Please check your subscriptions and retry.")
    {
    }
}
