using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Base class for subscription-billing failures that carry the HTTP status to surface to the API
/// caller. ExceptionMiddleware maps these to the repo's ErrorDetails response shape. Messages are
/// caller-safe — they never carry SDK/framework exception text or credential material.
/// </summary>
public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(string message, int? statusCode = null, Exception? innerException = null)
        : base(message)
    {
        StatusCode = statusCode;
    }

    /// <summary>HTTP status to surface to the caller; null maps to 500.</summary>
    public int? StatusCode { get; }
}

/// <summary>
/// The Maxio billing provider rejected, failed, or did not answer a call. StatusCode carries the
/// provider's status when one is known (transport failures and unknown outcomes surface as 502/503).
/// </summary>
public sealed class MaxioProviderException : SubscriptionBillingException
{
    public MaxioProviderException(string message, int? statusCode = null, Exception? innerException = null)
        : base(message, statusCode ?? 502, innerException)
    {
    }
}

/// <summary>
/// The caller-supplied plan is not one of the configured product family's plans
/// (the cross-operation invariant enforced before any subscription write).
/// </summary>
public sealed class MaxioPlanNotOfferedException : SubscriptionBillingException
{
    public MaxioPlanNotOfferedException(string message)
        : base(message, 404)
    {
    }
}