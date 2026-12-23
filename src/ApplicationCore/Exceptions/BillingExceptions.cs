using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The billing system understood the request and refused it.</summary>
    Rejected,
    /// <summary>The billing system could not be reached or answered unexpectedly. A write may or may not have happened.</summary>
    Unavailable,
    RateLimited,
    /// <summary>Missing or wrong settings on our side (credentials, site, product family).</summary>
    Misconfigured
}

public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, IReadOnlyList<string>? errors = null,
        TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        Errors = errors ?? Array.Empty<string>();
        RetryAfter = retryAfter;
    }

    public BillingFailure Failure { get; }

    /// <summary>Messages returned by the billing system, when it sent any.</summary>
    public IReadOnlyList<string> Errors { get; }

    public TimeSpan? RetryAfter { get; }
}

public class PlanNotFoundException : Exception
{
    public PlanNotFoundException(string planHandle) : base($"No subscription plan with handle '{planHandle}' exists.")
    {
    }
}

public class PaymentMethodRequiredException : Exception
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Plan '{planHandle}' requires a payment method, which this API does not collect.")
    {
    }
}
