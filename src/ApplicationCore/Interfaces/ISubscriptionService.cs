using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Application service for the subscribe hero flow.</summary>
public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Idempotently enrolls the user in a plan and returns the current Maxio state.</summary>
    Task<SubscriptionView> SubscribeAsync(string userId, string email, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionView>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}
