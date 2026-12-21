namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    /// <summary>Lists subscribe-able plans in the configured Maxio product family.</summary>
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Idempotently ensures a Maxio customer and subscription for the eShopOnWeb user.
    /// Repeating the same subscribe request returns the existing subscription.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken);

    /// <summary>Lists the signed-in user's Maxio subscriptions.</summary>
    Task<MySubscriptionsResult> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken);
}
