using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(string message, int statusCode = 500, string? code = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code ?? "billing_error";
    }

    public int StatusCode { get; }
    public string Code { get; }
}

public sealed class SubscriptionPlanNotFoundException : SubscriptionBillingException
{
    public SubscriptionPlanNotFoundException(string identifier)
        : base($"Subscription plan '{identifier}' was not found in the configured product family.", 404, "plan_not_found")
    {
    }
}

public sealed class ActiveSubscriptionConflictException : SubscriptionBillingException
{
    public ActiveSubscriptionConflictException(string message)
        : base(message, 409, "subscription_conflict")
    {
    }
}
