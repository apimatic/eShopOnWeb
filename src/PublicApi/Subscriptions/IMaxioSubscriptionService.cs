using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioSubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken);
    Task<(MySubscriptionResponse Subscription, bool Created)> SubscribeAsync(
        string planHandle,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<MySubscriptionResponse>> GetMySubscriptionsAsync(
        CancellationToken cancellationToken);
}

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException() : base("The requested subscription plan was not found.")
    {
    }
}

public sealed class SubscriptionRequiresPaymentMethodException : Exception
{
    public SubscriptionRequiresPaymentMethodException() : base("This plan requires a payment method before enrollment.")
    {
    }
}

public sealed class SubscriptionIdentityException : Exception
{
    public SubscriptionIdentityException() : base("The authenticated account could not be resolved.")
    {
    }
}
