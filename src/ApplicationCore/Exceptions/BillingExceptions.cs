using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached, timed out, failed, or rejected our credentials.
/// The message is safe to show to API callers; diagnostic detail belongs in the log.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>Required billing settings are missing or invalid, so no call was attempted.</summary>
public class BillingNotConfiguredException : BillingUnavailableException
{
    public BillingNotConfiguredException(string message) : base(message)
    {
    }
}

/// <summary>The billing system understood the request and refused it (validation failure).</summary>
public class BillingRequestRejectedException : Exception
{
    public BillingRequestRejectedException(IEnumerable<string> errors)
        : this(errors.ToArray())
    {
    }

    public BillingRequestRejectedException(params string[] errors)
        : base(errors.Length > 0 ? string.Join(" ", errors) : "The billing system rejected the request.")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>The requested plan is not offered (unknown handle, archived, or outside the configured family).</summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}
