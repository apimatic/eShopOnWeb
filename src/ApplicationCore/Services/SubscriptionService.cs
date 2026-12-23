using System;
using System.Collections.Generic;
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
    private const int MaxSettleChecks = 6;
    private static readonly TimeSpan _settleInterval = TimeSpan.FromMilliseconds(500);

    private readonly IBillingGateway _billingGateway;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway, IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var customer = await _billingGateway.FindCustomerAsync(BillingReference.ForCustomer(userName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string email, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(email, nameof(email));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = BillingReference.ForCustomer(userName);
        var customer = await _billingGateway.FindCustomerAsync(customerReference, cancellationToken);

        var subscriptions = customer is null
            ? Array.Empty<CustomerSubscription>()
            : await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var current = subscriptions.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.HasEnded);
        if (current is not null)
        {
            return new SubscribeResult(await SettleAsync(current, cancellationToken), Created: false);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        customer ??= await CreateCustomerAsync(customerReference, email, cancellationToken);

        var reference = BillingReference.ForSubscription(customerReference, plan.Handle, subscriptions);
        return await CreateSubscriptionAsync(customer, plan, reference, cancellationToken);
    }

    private async Task<BillingCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        // The billing system requires a full name, which eShopOnWeb does not collect.
        var newCustomer = new NewBillingCustomer(reference, FirstName: email.Split('@')[0], LastName: "Customer", email);
        try
        {
            var created = await _billingGateway.CreateCustomerAsync(newCustomer, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId} ({CustomerReference}).", created.Id, reference);
            return created;
        }
        catch (BillingException ex) when (MayAlreadyExist(ex))
        {
            var winner = await _billingGateway.FindCustomerAsync(reference, cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return winner;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan, string reference, CancellationToken cancellationToken)
    {
        try
        {
            var created = await _billingGateway.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, cancellationToken);
            _logger.LogInformation("Created subscription {SubscriptionId} ({SubscriptionReference}) in state {State}.", created.Id, reference, created.State);
            return new SubscribeResult(await SettleAsync(created, cancellationToken), Created: true);
        }
        catch (BillingException ex) when (MayAlreadyExist(ex))
        {
            var winner = await _billingGateway.FindSubscriptionAsync(reference, cancellationToken);
            if (winner is null || winner.HasEnded)
            {
                throw;
            }

            _logger.LogInformation("Subscription {SubscriptionReference} already existed; returning it.", reference);
            return new SubscribeResult(await SettleAsync(winner, cancellationToken), Created: false);
        }
    }

    /// <summary>
    /// A subscription another request is still creating is briefly "pending" and has no billing date yet.
    /// Waits a moment for it to leave that state so the user gets a meaningful confirmation.
    /// </summary>
    private async Task<CustomerSubscription> SettleAsync(CustomerSubscription subscription, CancellationToken cancellationToken)
    {
        for (var check = 0; check < MaxSettleChecks && subscription.IsPending && subscription.Reference is not null; check++)
        {
            await Task.Delay(_settleInterval, cancellationToken);
            try
            {
                subscription = await _billingGateway.FindSubscriptionAsync(subscription.Reference, cancellationToken) ?? subscription;
            }
            catch (BillingUnavailableException)
            {
                // The subscription exists; failing to refresh it must not turn that into an error.
                break;
            }
        }

        return subscription;
    }

    /// <summary>
    /// A rejection can mean a concurrent request claimed the reference first, and an unavailable response can
    /// hide a write that went through. Both are settled by looking the reference up.
    /// </summary>
    private static bool MayAlreadyExist(BillingException exception)
        => exception is BillingRejectedException or BillingUnavailableException;
}
