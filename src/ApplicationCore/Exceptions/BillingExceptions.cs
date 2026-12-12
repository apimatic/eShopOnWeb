using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base for failures reported by the billing integration. Messages are caller-safe: they never carry
/// provider SDK type names, URLs, credentials or request bodies.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The billing provider definitively refused the request (e.g. a 422 validation failure).</summary>
public sealed class BillingRejectedException : BillingException
{
    public BillingRejectedException(string message, IReadOnlyList<string> errors, int providerStatusCode,
        Exception? innerException = null) : base(message, innerException)
    {
        Errors = errors;
        ProviderStatusCode = providerStatusCode;
    }

    public IReadOnlyList<string> Errors { get; }

    public int ProviderStatusCode { get; }
}

/// <summary>
/// The billing provider could not be reached or could not serve the request (transport failure, timeout,
/// 5xx, throttling, our own credentials/configuration rejected, or an unreadable response). Nothing was
/// written, or the write was proven not to have landed.
/// </summary>
public sealed class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>
/// A write was sent but its outcome could not be established, not even by re-reading the provider. The
/// caller must record it as unknown and settle it later; it must not be reported as a failure.
/// </summary>
public sealed class BillingOutcomeUnknownException : BillingException
{
    public BillingOutcomeUnknownException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The requested plan is not one this application offers.</summary>
public sealed class InvalidSubscriptionPlanException : BillingException
{
    public InvalidSubscriptionPlanException(string planHandle)
        : base(string.IsNullOrWhiteSpace(planHandle)
            ? "A planHandle is required. Choose one from GET /api/subscription-plans."
            : $"'{planHandle}' is not an available subscription plan.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

/// <summary>The request conflicts with the shopper's current subscription state.</summary>
public sealed class SubscriptionConflictException : BillingException
{
    public SubscriptionConflictException(string message) : base(message)
    {
    }
}
