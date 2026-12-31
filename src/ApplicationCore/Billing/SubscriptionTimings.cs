using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>Time budgets of the subscription use cases. Their sum must stay well below the claim settlement window.</summary>
public record SubscriptionTimings
{
    /// <summary>Total time a read may take, provider retries included.</summary>
    public TimeSpan ReadBudget { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Total time a subscribe may take before its outcome has to be settled.</summary>
    public TimeSpan SubscribeBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Extra time to find out what became of a write that got no answer.</summary>
    public TimeSpan SettleBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a request waits for a concurrent one doing the same thing.</summary>
    public TimeSpan ConcurrentWait { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan ConcurrentPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);
}
