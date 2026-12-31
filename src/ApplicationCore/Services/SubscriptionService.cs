using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    // Serialises a user's own requests within this process, so a double-click is normally settled by the "already
    // subscribed" check. Across processes the unique references are what prevents duplicates. Users share a fixed set
    // of locks to keep memory bounded.
    private static readonly SemaphoreSlim[] _subscriberLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billingGateway;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway, IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _logger = logger;
    }

    /// <summary>
    /// How long to wait before each check on a record that is, or may be, still being created.
    /// </summary>
    public IReadOnlyList<TimeSpan> ReconcileDelays { get; init; } = new[]
    {
        TimeSpan.Zero, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)
    };

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.Price).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        var customer = await _billingGateway.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<PlanSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderBy(s => s.HasEnded).ThenByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Only plans on offer may be subscribed to; the billing system itself would accept any product on the site.
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle) ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var subscriberLock = _subscriberLocks[(uint)StringComparer.Ordinal.GetHashCode(subscriber.Reference) % _subscriberLocks.Length];
        await subscriberLock.WaitAsync(cancellationToken);
        try
        {
            return await SubscribeCoreAsync(subscriber, plan, cancellationToken);
        }
        finally
        {
            subscriberLock.Release();
        }
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(Subscriber subscriber, SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        var customer = await _billingGateway.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer is null)
        {
            (customer, _) = await CreateOrReconcileAsync(
                () => _billingGateway.CreateCustomerAsync(subscriber, cancellationToken),
                () => _billingGateway.FindCustomerAsync(subscriber.Reference, cancellationToken),
                cancellationToken);
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var current = subscriptions.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.HasEnded);
        if (current is not null)
        {
            return new SubscribeResult(await WaitUntilCreatedAsync(current, cancellationToken), Created: false);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException($"The plan '{plan.Handle}' requires a payment method, which cannot be provided here.");
        }

        var reference = NextSubscriptionReference(subscriber, plan, subscriptions);
        var (subscription, created) = await CreateOrReconcileAsync(
            () => _billingGateway.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, cancellationToken),
            () => _billingGateway.FindSubscriptionAsync(reference, cancellationToken),
            cancellationToken);
        subscription = await WaitUntilCreatedAsync(subscription, cancellationToken);

        _logger.LogInformation("Subscription {SubscriptionId} to plan {PlanHandle} is {State} (created: {Created}).",
            subscription.Id, plan.Handle, subscription.State, created);
        return new SubscribeResult(subscription, created);
    }

    /// <summary>
    /// Another request's signup can become visible before it is finished. At that point it has no billing date yet
    /// and may still fail, so it is not something to confirm to the shopper.
    /// </summary>
    private async Task<PlanSubscription> WaitUntilCreatedAsync(PlanSubscription subscription, CancellationToken cancellationToken)
    {
        if (subscription.Reference is null)
        {
            return subscription;
        }

        foreach (var delay in ReconcileDelays)
        {
            if (subscription.State != SubscriptionStates.Pending)
            {
                break;
            }
            await Task.Delay(delay, cancellationToken);
            subscription = await _billingGateway.FindSubscriptionAsync(subscription.Reference!, cancellationToken)
                ?? throw new BillingUnavailableException("The signup in progress did not complete.", outcomeUnknown: false);
        }
        return subscription;
    }

    /// <summary>
    /// The same for every concurrent attempt to subscribe, so that the billing system lets only one through, but new
    /// once a previous subscription has ended, because ended subscriptions keep their reference.
    /// </summary>
    private static string NextSubscriptionReference(Subscriber subscriber, SubscriptionPlan plan, IEnumerable<PlanSubscription> subscriptions)
    {
        var prefix = $"{subscriber.Reference}:{plan.Handle}:";
        var last = subscriptions
            .Where(s => s.Reference is not null && s.Reference.StartsWith(prefix, StringComparison.Ordinal))
            .Select(s => int.TryParse(s.Reference![prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0)
            .DefaultIfEmpty(0)
            .Max();
        return prefix + (last + 1).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Creates a record, falling back to the one that already carries the same reference. That covers losing a race
    /// against another request as well as a creation that succeeded although its response was lost.
    /// </summary>
    private async Task<(T Record, bool Created)> CreateOrReconcileAsync<T>(Func<Task<T>> create, Func<Task<T?>> find, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return (await create(), true);
        }
        catch (BillingRejectedException)
        {
            if (await find() is { } existing)
            {
                return (existing, false);
            }
            throw;
        }
        catch (BillingUnavailableException ex) when (ex.OutcomeUnknown)
        {
            _logger.LogWarning("Creating a {RecordType} had an unknown outcome; looking it up. {Reason}", typeof(T).Name, ex.Message);
            foreach (var delay in ReconcileDelays)
            {
                await Task.Delay(delay, cancellationToken);
                if (await find() is { } existing)
                {
                    return (existing, false);
                }
            }
            throw;
        }
    }
}
