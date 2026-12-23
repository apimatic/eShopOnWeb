using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing provider understood a request and refused it (for example, the plan needs a payment
/// method). <see cref="Errors"/> holds the provider's reasons, which are written for end users.
/// </summary>
public class BillingRequestRejectedException : Exception
{
    public BillingRequestRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing provider rejected the request.")
    {
        Errors = errors.ToArray();
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// The billing provider could not be used: it is not configured, unreachable, overloaded, or it
/// answered in a way this application does not understand. The outcome of the attempted operation is
/// unknown, so callers must be able to repeat it safely.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The requested plan does not exist in the catalog on sale.
/// </summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

/// <summary>
/// The authenticated user name does not match an eShopOnWeb account (for example, the account was
/// removed after the token was issued).
/// </summary>
public class SubscriberNotFoundException : Exception
{
    public SubscriberNotFoundException()
        : base("No account was found for the authenticated user.")
    {
    }
}
