using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string handle)
        : base($"No subscription plan with handle '{handle}' exists in the configured product family.")
    {
    }
}

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);

    Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(ApplicationUser user, string planHandle,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken);
}

internal sealed class SubscriptionService : ISubscriptionService
{
    private readonly IMaxioClient _client;
    private readonly ISubscriptionCatalog _catalog;
    private readonly ISubscriptionLock _lock;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(IMaxioClient client, ISubscriptionCatalog catalog, ISubscriptionLock lockService,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _catalog = catalog;
        _lock = lockService;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken) =>
        _catalog.GetPlansAsync(cancellationToken);

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(ApplicationUser user,
        string planHandle, CancellationToken cancellationToken)
    {
        var plans = await _catalog.GetPlansAsync(cancellationToken);
        var candidates = plans.Where(p =>
            string.Equals(p.ProductHandle, planHandle, StringComparison.OrdinalIgnoreCase)).ToList();
        // A product can expose several price points. Subscribing by product handle alone must
        // use the product's default price point, not an arbitrary catalog/custom one.
        var plan = candidates.FirstOrDefault(p => p.IsDefault) ?? candidates.FirstOrDefault()
                   ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            // The seeded plans do not require a payment profile. If a different catalog does,
            // say so clearly instead of relying on Maxio's validation error.
            throw new InvalidOperationException(
                $"Plan '{plan.ProductHandle}' requires a payment method, which this endpoint does not collect.");
        }

        var stableUserKey = SubscriptionReferences.StableUserKey(user);
        var subscriptionReference = SubscriptionReferences.Subscription(stableUserKey, plan.ProductHandle);
        var customerReference = SubscriptionReferences.Customer(stableUserKey);

        await using var lease = await _lock.AcquireAsync(user.Id, cancellationToken);

        // Idempotency: the deterministic reference means a repeated request (including a
        // double-click) returns the existing subscription rather than creating another.
        var existing = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return (_catalog.MapSubscription(existing, plans), false);
        }

        var customer = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        }

        MaxioSubscription created;
        try
        {
            created = await _client.CreateSubscriptionAsync(new MaxioSubscriptionRequest(
                CustomerId: customer.Id,
                ProductId: plan.ProductId,
                ProductHandle: plan.ProductHandle,
                PricePointId: plan.PricePointId,
                PricePointHandle: plan.PricePointHandle,
                Reference: subscriptionReference), cancellationToken);
        }
        catch (MaxioApiException ex) when (
            ex.StatusCode == HttpStatusCode.UnprocessableEntity &&
            ex.Message.Contains("reference", StringComparison.OrdinalIgnoreCase))
        {
            // The spec does not promise subscription.reference uniqueness, but if a provider
            // rejects the duplicate, return the winning subscription instead of an error.
            _logger.LogInformation("Maxio rejected a duplicate subscription reference; re-reading subscription");
            var racedSubscription = await _client.FindSubscriptionByReferenceAsync(subscriptionReference,
                cancellationToken);
            if (racedSubscription is null)
            {
                throw;
            }

            return (_catalog.MapSubscription(racedSubscription, plans), false);
        }

        _logger.LogInformation("Created Maxio subscription {SubscriptionId} for eShopOnWeb user {UserId}",
            created.Id, user.Id);

        return (_catalog.MapSubscription(created, plans), true);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerByReferenceAsync(
            SubscriptionReferences.Customer(SubscriptionReferences.StableUserKey(user)), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return await _catalog.MapSubscriptionsAsync(subscriptions, cancellationToken);
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, string reference,
        CancellationToken cancellationToken)
    {
        var email = user.Email ?? user.UserName ?? $"user-{user.Id}@users.invalid";
        try
        {
            return await _client.CreateCustomerAsync(reference, email, cancellationToken);
        }
        catch (MaxioApiException ex) when (
            ex.StatusCode == HttpStatusCode.UnprocessableEntity &&
            ex.Message.Contains("reference", StringComparison.OrdinalIgnoreCase))
        {
            // The spec makes customer.reference unique, so two concurrent first-time
            // subscriptions from different API instances can race here. Re-read the winner.
            _logger.LogInformation("Maxio customer reference already exists; re-reading customer");
            var racedCustomer = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (racedCustomer is null)
            {
                throw;
            }

            return racedCustomer;
        }
    }
}
