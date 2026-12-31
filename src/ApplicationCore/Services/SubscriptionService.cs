using System;
using System.Collections.Generic;
using System.Globalization;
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
    // ApplicationUser has no first/last name, and the provider insists on both.
    private const string CustomerLastName = "eShopOnWeb";
    private const int MaxReferenceRounds = 5;

    private readonly IBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly IShopperDirectory _shoppers;
    private readonly SubscriptionTimings _timings;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly BillingWriteGuard _writes;

    public SubscriptionService(
        IBillingGateway gateway,
        IBillingClaimStore claims,
        IShopperDirectory shoppers,
        SubscriptionTimings timings,
        TimeProvider clock,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _shoppers = shoppers;
        _timings = timings;
        _logger = logger;
        _writes = new BillingWriteGuard(claims, timings, clock, logger);
    }

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken) =>
        new ProviderReadBudget(_timings.ReadBudget, cancellationToken).RunAsync(_gateway.ListPlansAsync);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string? userName, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReferenceOf(await GetShopperAsync(userName));
        var reads = new ProviderReadBudget(_timings.ReadBudget, cancellationToken);

        // Always answered by the provider: local claims may be missing (in-memory database) or out of date.
        var customer = await reads.RunAsync(ct => _gateway.FindCustomerAsync(customerReference, ct));
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await reads.RunAsync(ct => _gateway.ListSubscriptionsAsync(customer.Id, ct));
        await SettleUnknownClaimsAsync(customerReference, customer, subscriptions, cancellationToken);

        return subscriptions
            .OrderBy(s => s.HasEnded)
            .ThenByDescending(s => s.CreatedAt)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string? userName, string? planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailure.InvalidRequest, "A planHandle is required.");
        }

        var shopper = await GetShopperAsync(userName);
        var reads = new ProviderReadBudget(_timings.ReadBudget, cancellationToken);
        var plan = await GetOfferedPlanAsync(planHandle.Trim(), reads);

        var customerReference = CustomerReferenceOf(shopper);
        var customer = await EnsureCustomerAsync(shopper, customerReference, reads, cancellationToken);
        if (customer is null)
        {
            return SubscribeResult.Awaiting;
        }

        var subscriptions = await reads.RunAsync(ct => _gateway.ListSubscriptionsAsync(customer.Id, ct));
        var referencePrefix = $"{customerReference}:{plan.Handle}:";
        var running = subscriptions.FirstOrDefault(s => IsRunningSubscriptionTo(s, plan, referencePrefix));
        if (running is not null)
        {
            _logger.LogInformation("Customer {CustomerId} already has subscription {SubscriptionId} to {PlanHandle}.", customer.Id, running.Id, plan.Handle);
            return new(SubscribeOutcome.AlreadySubscribed, running);
        }

        // The reference is derived, not random: concurrent requests and restarted processes arrive at the same
        // one and so compete for the same claim. Subscribing again after a cancellation moves on to the next.
        var round = NextRound(subscriptions, referencePrefix);
        for (var i = 0; i < MaxReferenceRounds; i++, round++)
        {
            var reference = referencePrefix + round.ToString(CultureInfo.InvariantCulture);
            var result = await _writes.CreateOnceAsync(
                new BillingWrite<CustomerSubscription>(
                    BillingClaimKind.Subscription,
                    reference,
                    customerReference,
                    FindAsync: ct => _gateway.FindSubscriptionAsync(reference, ct),
                    LoadAsync: _gateway.GetSubscriptionAsync,
                    CreateAsync: () => _gateway.CreateSubscriptionAsync(customer.Id, plan.Handle, reference),
                    IdOf: s => s.Id),
                reads,
                cancellationToken);

            if (result.Value is null)
            {
                return SubscribeResult.Awaiting;
            }
            if (result.Created)
            {
                _logger.LogInformation("Subscription {SubscriptionId} to {PlanHandle} created for customer {CustomerId}.", result.Value.Id, plan.Handle, customer.Id);
                return new(SubscribeOutcome.Created, result.Value);
            }
            if (IsRunningSubscriptionTo(result.Value, plan, referencePrefix))
            {
                return new(SubscribeOutcome.AlreadySubscribed, result.Value);
            }
            // That reference belongs to a subscription that has ended (or was moved to another plan).
        }

        throw new BillingException(BillingFailure.ProviderFault, "The subscription could not be created. Please contact support.");
    }

    private async Task<Shopper> GetShopperAsync(string? userName)
    {
        var shopper = string.IsNullOrWhiteSpace(userName) ? null : await _shoppers.FindAsync(userName);
        return shopper ?? throw new BillingException(BillingFailure.UnknownShopper, "The signed-in user no longer exists.");
    }

    private async Task<SubscriptionPlan> GetOfferedPlanAsync(string planHandle, ProviderReadBudget reads)
    {
        var offered = await reads.RunAsync(_gateway.ListPlansAsync);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is not null)
        {
            return plan;
        }

        throw offered.IsTruncated
            ? new BillingException(BillingFailure.Unavailable, "The plan could not be verified right now. Please try again later.")
            : new BillingException(BillingFailure.PlanNotFound, "There is no such subscription plan. See GET /api/subscription-plans for the available ones.");
    }

    private async Task<BillingCustomer?> EnsureCustomerAsync(Shopper shopper, string customerReference, ProviderReadBudget reads, CancellationToken cancellationToken)
    {
        var existing = await reads.RunAsync(ct => _gateway.FindCustomerAsync(customerReference, ct));
        if (existing is not null)
        {
            return existing;
        }

        var email = string.IsNullOrWhiteSpace(shopper.Email) ? shopper.UserName : shopper.Email;
        var details = new BillingCustomerDetails(customerReference, email.Split('@')[0], CustomerLastName, email);

        var result = await _writes.CreateOnceAsync(
            new BillingWrite<BillingCustomer>(
                BillingClaimKind.Customer,
                customerReference,
                customerReference,
                FindAsync: ct => _gateway.FindCustomerAsync(customerReference, ct),
                LoadAsync: (_, ct) => _gateway.FindCustomerAsync(customerReference, ct),
                CreateAsync: () => _gateway.CreateCustomerAsync(details),
                IdOf: c => c.Id),
            reads,
            cancellationToken);

        if (result.Created)
        {
            _logger.LogInformation("Billing customer {CustomerId} created.", result.Value!.Id);
        }
        return result.Value;
    }

    /// <summary>Uses what was just read from the provider to close claims left open by a lost response.</summary>
    private async Task SettleUnknownClaimsAsync(string customerReference, BillingCustomer customer,
        IReadOnlyList<CustomerSubscription> subscriptions, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var claim in await _claims.ListUnknownAsync(customerReference, cancellationToken))
            {
                var providerId = claim.Kind == BillingClaimKind.Customer
                    ? customer.Id
                    : subscriptions.FirstOrDefault(s => s.Reference == claim.Reference)?.Id;
                if (providerId is not null)
                {
                    await _writes.RecordAsync(claim, providerId.Value);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The shopper asked for a list, which we have; the claims are settled next time.
            _logger.LogWarning("Could not settle open billing claims: {Error}", ex.Message);
        }
    }

    /// <summary>
    /// The user name rather than the user id: baskets and orders already use it, and ids are regenerated
    /// whenever the in-memory identity store is re-seeded, which would create a new customer every restart.
    /// </summary>
    private static string CustomerReferenceOf(Shopper shopper) => shopper.UserName.ToLowerInvariant();

    private static bool IsRunningSubscriptionTo(CustomerSubscription subscription, SubscriptionPlan plan, string referencePrefix)
    {
        if (subscription.HasEnded)
        {
            return false;
        }
        // Some provider sites leave the plan out of a subscription; our own reference still names it.
        return subscription.PlanHandle is null
            ? subscription.Reference?.StartsWith(referencePrefix, StringComparison.Ordinal) == true
            : string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase);
    }

    private static int NextRound(IEnumerable<CustomerSubscription> subscriptions, string referencePrefix) =>
        1 + subscriptions
            .Select(s => s.Reference)
            .Where(r => r?.StartsWith(referencePrefix, StringComparison.Ordinal) == true)
            .Select(r => int.TryParse(r![referencePrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();
}
