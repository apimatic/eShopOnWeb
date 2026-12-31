using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    private const int MaxGenerationsPerRequest = 3;

    private readonly IBillingGateway _gateway;
    private readonly ClaimedBillingWriter _writer;
    private readonly IShopperContactService _contacts;
    private readonly TimeProvider _clock;
    private readonly BillingTimings _timings;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway gateway, ClaimedBillingWriter writer, IShopperContactService contacts,
        TimeProvider clock, BillingTimings timings, IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _writer = writer;
        _contacts = contacts;
        _clock = clock;
        _timings = timings;
        _logger = logger;
    }

    public Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        WithinAsync(_timings.ReadBudget, _gateway.ListPlansAsync, cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken) =>
        WithinAsync<IReadOnlyList<CustomerSubscription>>(_timings.ReadBudget, async token =>
        {
            // Always from the provider: local claims may be gone (in-memory database) and never show current state.
            var customer = await _gateway.FindCustomerAsync(BillingReferences.ForCustomer(userName), token);
            if (customer == null)
            {
                return Array.Empty<CustomerSubscription>();
            }

            var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, token);
            return subscriptions.OrderBy(s => s.IsEnded).ThenByDescending(s => s.CreatedAt).ToList();
        }, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailure.InvalidRequest, "planHandle is required.");
        }
        return WithinAsync(_timings.SubscribeBudget, token => SubscribeCoreAsync(userName, planHandle.Trim(), token), cancellationToken);
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(string userName, string planHandle, CancellationToken cancellationToken)
    {
        var plan = await GetOfferedPlanAsync(planHandle, cancellationToken);
        var customer = await EnsureCustomerAsync(userName, cancellationToken);

        var existing = await ListOnceCreatedAsync(customer.Id, plan.Handle, cancellationToken);
        var live = existing.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.IsEnded);
        if (live != null)
        {
            return live.IsBeingCreated
                ? new SubscribeResult(SubscribeOutcome.Pending, plan, null)
                : AlreadySubscribed(plan, live);
        }

        var firstGeneration = BillingReferences.NextGeneration(customer.Reference, plan.Handle, existing);
        for (var generation = firstGeneration; generation < firstGeneration + MaxGenerationsPerRequest; generation++)
        {
            var reference = BillingReferences.ForSubscription(customer.Reference, plan.Handle, generation);
            var result = await _writer.WriteOnceAsync(
                _gateway.Scope, BillingClaimKind.Subscription, reference, customer.Reference,
                find: token => _gateway.FindSubscriptionAsync(reference, customer.Reference, token),
                create: () => _gateway.CreateSubscriptionAsync(customer.Id, plan, reference),
                providerId: s => s.Id,
                cancellationToken);

            if (result.Value == null || result.Value.IsBeingCreated)
            {
                return new SubscribeResult(SubscribeOutcome.Pending, plan, null);
            }
            if (result.Created)
            {
                if (result.Value.IsEnded)
                {
                    _logger.LogWarning("Subscription {SubscriptionId} was created in state {State}", result.Value.Id, result.Value.State);
                    throw new BillingException(BillingFailure.Rejected, "The subscription could not be started.");
                }
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for customer {CustomerId}",
                    result.Value.Id, plan.Handle, customer.Id);
                return new SubscribeResult(SubscribeOutcome.Created, plan, result.Value);
            }
            if (!result.Value.IsEnded)
            {
                return AlreadySubscribed(plan, result.Value);
            }
            // An ended subscription the customer's list had not shown yet: its reference is used up, take the next.
        }

        throw new BillingException(BillingFailure.Unavailable, "The subscription could not be started right now. Please try again shortly.");
    }

    /// <summary>
    /// Lists the customer's subscriptions, waiting for one to this plan that another request is creating right now:
    /// it is listed before the provider decides whether to keep it.
    /// </summary>
    private async Task<IReadOnlyList<CustomerSubscription>> ListOnceCreatedAsync(int customerId, string planHandle, CancellationToken cancellationToken)
    {
        var giveUpAt = _clock.GetUtcNow() + _timings.DuplicateWait;
        while (true)
        {
            var subscriptions = await _gateway.ListSubscriptionsAsync(customerId, cancellationToken);
            var undecided = subscriptions.Any(s => s.PlanHandle == planHandle && s.IsBeingCreated);
            if (!undecided || _clock.GetUtcNow() >= giveUpAt)
            {
                return subscriptions;
            }
            await Task.Delay(_timings.DuplicatePollInterval, _clock, cancellationToken);
        }
    }

    private async Task<SubscriptionPlan> GetOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var catalog = await _gateway.ListPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => p.Handle == planHandle);
        if (plan != null)
        {
            return plan;
        }

        throw catalog.IsTruncated
            ? new BillingException(BillingFailure.ProviderFailure, "The plan catalog could not be read completely.")
            : new BillingException(BillingFailure.PlanNotFound, "The requested subscription plan is not offered.");
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(string userName, CancellationToken cancellationToken)
    {
        var reference = BillingReferences.ForCustomer(userName);
        var customer = await _gateway.FindCustomerAsync(reference, cancellationToken);
        if (customer != null)
        {
            return customer;
        }

        var details = await DescribeCustomerAsync(userName, reference, cancellationToken);
        var result = await _writer.WriteOnceAsync(
            _gateway.Scope, BillingClaimKind.Customer, reference, reference,
            find: token => _gateway.FindCustomerAsync(reference, token),
            create: () => _gateway.CreateCustomerAsync(details),
            providerId: c => c.Id,
            cancellationToken);

        // Not "pending": without a customer no subscription was requested, so the shopper has to ask again.
        return result.Value ?? throw new BillingException(BillingFailure.Unavailable,
            "Your billing account is still being set up and you have not been subscribed. Please try again shortly.");
    }

    private async Task<NewBillingCustomer> DescribeCustomerAsync(string userName, string reference, CancellationToken cancellationToken)
    {
        // Usernames are email addresses in this shop, but only the account's own email is authoritative.
        var email = await _contacts.GetEmailAsync(userName, cancellationToken) ?? userName.Trim();
        var at = email.LastIndexOf('@');
        if (at <= 0 || at == email.Length - 1)
        {
            throw new BillingException(BillingFailure.InvalidRequest, "Your account needs an email address before you can subscribe.");
        }

        // The provider requires both names and the shop never asks for them.
        return new NewBillingCustomer(reference, FirstName: email[..at], LastName: "eShop shopper", email);
    }

    private SubscribeResult AlreadySubscribed(SubscriptionPlan plan, CustomerSubscription subscription)
    {
        _logger.LogInformation("Subscription {SubscriptionId} to plan {PlanHandle} already exists; nothing created",
            subscription.Id, plan.Handle);
        return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, plan, subscription);
    }

    private async Task<T> WithinAsync<T>(TimeSpan budget, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(budget, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await action(linked.Token);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable, "Billing is taking too long to respond. Please try again shortly.", ex);
        }
    }
}
