using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>Base for expected subscription failures; StatusCode is the HTTP status to surface.</summary>
public abstract class SubscriptionException : Exception
{
    protected SubscriptionException(string message, int statusCode, Exception? inner = null) : base(message, inner)
        => StatusCode = statusCode;

    public int StatusCode { get; }
}

/// <summary>The requested plan is not offered (400).</summary>
public class SubscriptionPlanNotFoundException : SubscriptionException
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Plan '{planHandle}' is not an available subscription plan.", 400) { }
}

/// <summary>The plan listing was cut short, so absence of a plan cannot be concluded (503).</summary>
public class SubscriptionCatalogIncompleteException : SubscriptionException
{
    public SubscriptionCatalogIncompleteException()
        : base("The plan catalog could not be fully read; please retry.", 503) { }
}

/// <summary>Another request for the same subscription is being processed (409).</summary>
public class SubscriptionInProgressException : SubscriptionException
{
    public SubscriptionInProgressException()
        : base("A subscription request for this plan is already being processed.", 409) { }
}

/// <summary>The billing provider may or may not have acted; the claim is kept and settled later (202).</summary>
public class SubscriptionOutcomeUnknownException : SubscriptionException
{
    public SubscriptionOutcomeUnknownException(Exception? inner = null)
        : base("The subscription outcome is not yet known. Check /api/my-subscriptions shortly; do not resubmit.", 202, inner) { }
}

/// <summary>The billing provider rejected the request (422).</summary>
public class SubscriptionRejectedException : SubscriptionException
{
    public SubscriptionRejectedException(string message, Exception? inner = null) : base(message, 422, inner) { }
}

/// <summary>The billing provider is unavailable or misbehaving (502).</summary>
public class BillingProviderUnavailableException : SubscriptionException
{
    public BillingProviderUnavailableException(string message, Exception? inner = null) : base(message, 502, inner) { }
}
