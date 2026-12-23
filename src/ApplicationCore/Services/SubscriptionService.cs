using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    /// <summary>What a caller waits at most, plus <see cref="BillingWriteGuard.SettlementBudget"/> after a failed write.</summary>
    public static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(30);

    private const int MaxAttempts = 3;

    private readonly IBillingGateway _gateway;
    private readonly BillingWriteGuard _writeGuard;
    private readonly TimeProvider _time;

    public SubscriptionService(IBillingGateway gateway, BillingWriteGuard writeGuard, TimeProvider time)
    {
        _gateway = gateway;
        _writeGuard = writeGuard;
        _time = time;
    }

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken = default) =>
        WithinBudgetAsync((token, _) => _gateway.ListPlansAsync(token), cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default) =>
        WithinBudgetAsync(async (token, _) =>
        {
            var customer = await _gateway.FindCustomerAsync(subscriber.Reference, token);
            return customer is null
                ? Array.Empty<CustomerSubscription>()
                : await _gateway.ListSubscriptionsAsync(customer.Id, token);
        }, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        return WithinBudgetAsync(async (token, deadline) =>
        {
            var plan = await FindOfferedPlanAsync(planHandle, token);

            var customer = await EnsureCustomerAsync(subscriber, cancellationToken, token, deadline);
            if (customer is null)
            {
                return new SubscribeResult(SubscribeStatus.Pending, plan, null);
            }

            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, token);
                var referencePrefix = $"{subscriber.Reference}:{plan.Handle}:";

                var held = subscriptions.FirstOrDefault(s => s.IsLive && IsForPlan(s, plan.Handle, referencePrefix));
                if (held is not null)
                {
                    return new SubscribeResult(SubscribeStatus.AlreadySubscribed, plan, held);
                }

                // Concurrent requests see the same history and so compete for the same reference, while a shopper
                // returning after a cancellation gets a new one.
                var reference = referencePrefix + NextSequence(subscriptions, referencePrefix);

                var write = await _writeGuard.RunAsync(BillingClaimKind.Subscription, reference,
                    ct => _gateway.FindSubscriptionAsync(reference, ct),
                    ct => _gateway.CreateSubscriptionAsync(customer.Id, plan, reference, ct),
                    cancellationToken, deadline);

                if (write.Value is null)
                {
                    return new SubscribeResult(SubscribeStatus.Pending, plan, null);
                }
                if (write.Created || write.Value.IsLive)
                {
                    return new SubscribeResult(
                        write.Created ? SubscribeStatus.Created : SubscribeStatus.AlreadySubscribed, plan, write.Value);
                }
                // That one was cancelled after we read the list. Read it again to move on to the next reference.
            }

            return new SubscribeResult(SubscribeStatus.Pending, plan, null);
        }, cancellationToken);
    }

    private async Task<SubscriptionPlan> FindOfferedPlanAsync(string planHandle, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new UnknownSubscriptionPlanException();
        }

        var offered = await _gateway.ListPlansAsync(token);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null && offered.IsTruncated)
        {
            throw new BillingProviderException(BillingFailure.Unavailable, "The plan could not be verified right now.");
        }

        return plan ?? throw new UnknownSubscriptionPlanException();
    }

    private async Task<BillingCustomer?> EnsureCustomerAsync(Subscriber subscriber, CancellationToken callerToken,
        CancellationToken token, CancellationToken deadline)
    {
        var customer = await _gateway.FindCustomerAsync(subscriber.Reference, token);
        if (customer is not null)
        {
            return customer;
        }

        var write = await _writeGuard.RunAsync(BillingClaimKind.Customer, subscriber.Reference,
            ct => _gateway.FindCustomerAsync(subscriber.Reference, ct),
            ct => _gateway.CreateCustomerAsync(subscriber, ct),
            callerToken, deadline);
        return write.Value;
    }

    private static bool IsForPlan(CustomerSubscription subscription, string planHandle, string referencePrefix) =>
        subscription.PlanHandle is not null
            ? string.Equals(subscription.PlanHandle, planHandle, StringComparison.Ordinal)
            : subscription.Reference?.StartsWith(referencePrefix, StringComparison.Ordinal) == true;

    private static int NextSequence(IEnumerable<CustomerSubscription> subscriptions, string referencePrefix) =>
        1 + subscriptions
            .Where(s => s.Reference?.StartsWith(referencePrefix, StringComparison.Ordinal) == true)
            .Select(s => int.TryParse(s.Reference!.AsSpan(referencePrefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out var sequence) ? sequence : 0)
            .DefaultIfEmpty(0)
            .Max();

    /// <summary>
    /// Runs an operation with two tokens: one that also follows the caller, for reads and waiting, and the bare
    /// deadline, for writes that must not be abandoned halfway because a browser tab was closed.
    /// </summary>
    private async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, CancellationToken, Task<T>> operation,
        CancellationToken callerToken)
    {
        using var deadline = new CancellationTokenSource(OperationBudget, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline.Token);
        try
        {
            return await operation(linked.Token, deadline.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            throw new BillingProviderException(BillingFailure.Unavailable, "The billing provider did not answer in time.", ex);
        }
    }
}
