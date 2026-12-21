using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscriptionMutationResult> SubscribeAsync(
        SubscriptionIdentity identity, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        SubscriptionIdentity identity, CancellationToken cancellationToken = default);
}

/// <param name="Created">True when this call created the subscription; false for an idempotent replay.</param>
public sealed record SubscriptionMutationResult(SubscriptionDto Subscription, bool Created);

/// <summary>The requested plan is not an active plan in the configured Maxio family.</summary>
public sealed class InvalidPlanException : Exception
{
    public InvalidPlanException(string planHandle)
        : base($"The plan '{planHandle}' is not available in the configured subscription catalog.")
    {
    }
}

/// <summary>The shopper already has a conflicting subscription record in Maxio.</summary>
public sealed class SubscriptionConflictException : Exception
{
    public SubscriptionConflictException(string message) : base(message)
    {
    }
}

/// <summary>
/// Serializes mutations per shopper inside this instance. Maxio itself enforces reference
/// uniqueness (via the spec's 422 error response), which covers concurrent API instances too.
/// </summary>
public sealed class SubscriptionMutationLocks
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Releaser(gate);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        public Releaser(SemaphoreSlim gate) => _gate = gate;
        public void Dispose() => _gate.Release();
    }
}

/// <summary>
/// Subscription use cases. Maxio remains the system of record: no subscription state is
/// persisted in the eShopOnWeb database, so the integration works with the in-memory provider.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const string PlansCacheKey = "eshop.maxio.subscription-plans";
    private static readonly TimeSpan PlansCacheTtl = TimeSpan.FromSeconds(60);

    private readonly IMaxioBillingClient _client;
    private readonly IMemoryCache _cache;
    private readonly MaxioOptions _options;
    private readonly SubscriptionMutationLocks _locks;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioBillingClient client,
        IMemoryCache cache,
        IOptions<MaxioOptions> options,
        SubscriptionMutationLocks locks,
        ILogger<SubscriptionService> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _locks = locks ?? throw new ArgumentNullException(nameof(locks));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _cache.GetOrCreateAsync(PlansCacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = PlansCacheTtl;
            var products = await _client.ListFamilyProductsAsync(_options.ProductFamilyHandle, cancellationToken).ConfigureAwait(false);
            return products
                .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(SubscriptionPlanDto.FromMaxio)
                .OrderBy(p => p.PriceInCents)
                .ThenBy(p => p.Handle, StringComparer.Ordinal)
                .ToList();
        }).ConfigureAwait(false);

        return plans ?? new List<SubscriptionPlanDto>();
    }

    public async Task<SubscriptionMutationResult> SubscribeAsync(
        SubscriptionIdentity identity, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new InvalidPlanException(planHandle ?? string.Empty);
        }

        var plans = await GetPlansAsync(cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidPlanException(planHandle);

        using (await _locks.AcquireAsync(identity.CustomerReference, cancellationToken).ConfigureAwait(false))
        {
            var customer = await EnsureCustomerAsync(identity, cancellationToken).ConfigureAwait(false);
            var reference = identity.SubscriptionReferenceFor(plan.Handle);
            var subscription = await FindReusableSubscriptionAsync(reference, customer.Id, plan.Handle, cancellationToken).ConfigureAwait(false);

            if (subscription is not null)
            {
                _logger.LogInformation("Reusing existing Maxio subscription {SubscriptionId} for customer {CustomerId}.",
                    subscription.Id, customer.Id);
                return new SubscriptionMutationResult(SubscriptionDto.FromMaxio(subscription), Created: false);
            }

            MaxioBillingSubscription created;
            try
            {
                created = await _client.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, cancellationToken).ConfigureAwait(false);
            }
            catch (MaxioApiException ex) when (ex.IsReferenceConflict)
            {
                // A different API instance may have won the race. The reference is deterministic,
                // so read back the record it created rather than creating a duplicate.
                var existing = await FindReusableSubscriptionAsync(reference, customer.Id, plan.Handle, cancellationToken).ConfigureAwait(false);
                if (existing is null)
                {
                    throw;
                }

                created = existing;
                _logger.LogInformation("Resolved Maxio reference race for customer {CustomerId}.", customer.Id);
                return new SubscriptionMutationResult(SubscriptionDto.FromMaxio(created), Created: false);
            }

            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId}.", created.Id, customer.Id);
            return new SubscriptionMutationResult(SubscriptionDto.FromMaxio(created), Created: true);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        SubscriptionIdentity identity, CancellationToken cancellationToken = default)
    {
        var customer = await _client.FindCustomerByReferenceAsync(identity.CustomerReference, cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        return subscriptions
            .Where(s => s.CustomerId is null || s.CustomerId == customer.Id)
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(SubscriptionDto.FromMaxio)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionIdentity identity, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerByReferenceAsync(identity.CustomerReference, cancellationToken).ConfigureAwait(false);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            customer = await _client.CreateCustomerAsync(
                identity.FirstName, identity.LastName, identity.Email, identity.CustomerReference, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Created Maxio customer {CustomerId} for an eShopOnWeb shopper.", customer.Id);
            return customer;
        }
        catch (MaxioApiException ex) when (ex.IsReferenceConflict)
        {
            var racedCustomer = await _client.FindCustomerByReferenceAsync(identity.CustomerReference, cancellationToken).ConfigureAwait(false);
            if (racedCustomer is null)
            {
                throw;
            }

            customer = racedCustomer;
            _logger.LogInformation("Resolved Maxio customer reference race; using customer {CustomerId}.", customer.Id);
            return customer;
        }
    }

    private async Task<MaxioBillingSubscription?> FindReusableSubscriptionAsync(
        string reference, int customerId, string planHandle, CancellationToken cancellationToken)
    {
        var subscription = await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        if (subscription is null)
        {
            return null;
        }

        if ((subscription.CustomerId is not null && subscription.CustomerId != customerId) ||
            !string.Equals(subscription.ProductHandle, planHandle, StringComparison.OrdinalIgnoreCase))
        {
            throw new SubscriptionConflictException(
                $"The stored subscription {subscription.Id} does not match the requested shopper and plan.");
        }

        return subscription;
    }
}
