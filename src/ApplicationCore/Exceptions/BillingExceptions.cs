using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>Base type for failures of the subscription billing capability.</summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The requested plan is not one the configured catalog offers.</summary>
public sealed class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string productHandle)
        : base($"'{productHandle}' is not an available subscription plan.")
    {
        ProductHandle = productHandle;
    }

    public string ProductHandle { get; }
}

/// <summary>Another request for the same shopper (and plan) is still in flight.</summary>
public sealed class SubscriptionInProgressException : BillingException
{
    public SubscriptionInProgressException(string message) : base(message)
    {
    }
}

/// <summary>The billing system rejected the request (a 4xx the shopper can act on).</summary>
public sealed class BillingRequestRejectedException : BillingException
{
    public BillingRequestRejectedException(int statusCode, IReadOnlyList<string> errors, Exception? innerException = null)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.", innerException)
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// The billing system could not be reached, answered with a server error, refused our credentials,
/// or answered with something unreadable. Never the shopper's fault.
/// </summary>
public sealed class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, int? providerStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderStatusCode = providerStatusCode;
    }

    public int? ProviderStatusCode { get; }
}
