using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base type for failures of the subscription billing capability.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>
/// The billing system understood the request and rejected it on business grounds
/// (for example: the plan needs a payment method the shopper has not provided).
/// </summary>
public class BillingValidationException : BillingException
{
    public BillingValidationException(IEnumerable<string> errors, Exception? innerException = null)
        : this(errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToArray(), innerException)
    {
    }

    public BillingValidationException(string error) : this(new[] { error })
    {
    }

    private BillingValidationException(string[] errors, Exception? innerException)
        : base(errors.Length == 0 ? "The billing system rejected the request." : string.Join(" ", errors), innerException)
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// The requested plan is not part of the catalog offered to shoppers.
/// </summary>
public class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string message) : base(message)
    {
    }
}

/// <summary>
/// The billing system could not be reached or did not answer usefully (outage, timeout,
/// rate limiting, rejected credentials). The caller may retry later; subscribing is idempotent.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>
/// The billing integration has not been (correctly) configured for this deployment.
/// </summary>
public class BillingNotConfiguredException : BillingException
{
    public BillingNotConfiguredException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
