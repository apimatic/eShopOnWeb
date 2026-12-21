using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription domain logic. Maxio remains the system of record: the mapping from an
/// eShopOnWeb user to a Maxio customer is encoded in the (unique) customer reference, so
/// no local database table or migration is needed.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    // Serializes the lookup-then-create sequence inside this process. Maxio's unique
    // reference constraint covers concurrent requests from other instances.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SubscribeGates = new();

    private readonly IMaxioClient _maxio;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(IMaxioClient maxio, IOptions<MaxioOptions> options, ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListSubscriptionPlansAsync(cancellationToken).ConfigureAwait(false);
        return products
            // Card-required plans cannot be enrolled by this card-free flow.
            .Where(product => !product.IsArchived
                && !product.RequireCreditCard
                && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(ToPlanDto)
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscriptionMutationResult> SubscribeAsync(
        string userKey,
        string? email,
        string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var plans = await GetPlansAsync(cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null || string.IsNullOrWhiteSpace(plan.Handle))
        {
            throw new PlanNotFoundException(planHandle);
        }

        var subscriptionReference = SubscriptionReferences.ForSubscription(userKey, plan.Handle);
        var gate = SubscribeGates.GetOrAdd(subscriptionReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                _logger.LogInformation("Subscription {Reference} already exists; returning it unchanged.", subscriptionReference);
                return new SubscriptionMutationResult(ToSubscriptionDto(existing), Created: false);
            }

            var customer = await EnsureCustomerAsync(userKey, email, cancellationToken).ConfigureAwait(false);

            MaxioSubscription created;
            try
            {
                created = await _maxio.CreateSubscriptionAsync(
                    customer.Id,
                    plan.Handle,
                    subscriptionReference,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (MaxioApiException ex) when (ex.IsDuplicateReference)
            {
                // A concurrent request won the race; adopt the subscription it created.
                var racedSubscription = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken).ConfigureAwait(false);
                if (racedSubscription is null)
                {
                    throw;
                }

                created = racedSubscription;
            }

            _logger.LogInformation("Created subscription {Reference} with Maxio id {Id}.", subscriptionReference, created.Id);
            return new SubscriptionMutationResult(ToSubscriptionDto(created, customer), Created: true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        string userKey,
        CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(SubscriptionReferences.ForCustomer(userKey), cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        var familyHandle = _options.Value.ProductFamilyHandle;

        return subscriptions
            .Where(subscription => subscription.Product?.ProductFamily?.Handle is not null
                && string.Equals(subscription.Product.ProductFamily.Handle, familyHandle, StringComparison.OrdinalIgnoreCase))
            .Select(subscription => ToSubscriptionDto(subscription, customer))
            .OrderByDescending(subscription => subscription.Id)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string userKey, string? email, CancellationToken cancellationToken)
    {
        var reference = SubscriptionReferences.ForCustomer(userKey);
        var customer = await _maxio.FindCustomerAsync(reference, cancellationToken).ConfigureAwait(false);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            return await _maxio.CreateCustomerAsync(reference, email, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateReference)
        {
            // Another request created the customer first; use the existing record.
            var racedCustomer = await _maxio.FindCustomerAsync(reference, cancellationToken).ConfigureAwait(false);
            if (racedCustomer is null)
            {
                throw;
            }

            return racedCustomer;
        }
    }

    private static SubscriptionPlanDto ToPlanDto(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        ProductFamilyHandle = product.ProductFamily?.Handle,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static SubscriptionDto ToSubscriptionDto(MaxioSubscription subscription, MaxioCustomer? fallbackCustomer = null)
        => new()
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            Interval = subscription.Product?.Interval ?? 0,
            IntervalUnit = subscription.Product?.IntervalUnit,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CustomerId = subscription.Customer?.Id ?? fallbackCustomer?.Id ?? 0,
            CustomerReference = subscription.Customer?.Reference ?? fallbackCustomer?.Reference
        };
}
