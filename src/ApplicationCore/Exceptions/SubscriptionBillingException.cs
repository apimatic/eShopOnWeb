using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

public enum SubscriptionBillingFailure
{
    Validation,
    ProviderUnavailable,
    Configuration
}

public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(
        string message,
        SubscriptionBillingFailure failure = SubscriptionBillingFailure.ProviderUnavailable,
        IReadOnlyList<string>? errors = null,
        int? providerStatusCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        Errors = errors ?? Array.Empty<string>();
        ProviderStatusCode = providerStatusCode;
    }

    public SubscriptionBillingFailure Failure { get; }
    public IReadOnlyList<string> Errors { get; }
    public int? ProviderStatusCode { get; }
}
