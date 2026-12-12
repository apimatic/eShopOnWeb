using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum SettleStatus
{
    /// <summary>Maxio holds the record; the claim is now marked Created.</summary>
    Found,

    /// <summary>Maxio definitely does not hold the record; the claim has been released.</summary>
    NotFound,

    /// <summary>Maxio could not be read; the claim is marked Unknown for the reconciler.</summary>
    Unknown
}

public sealed record CustomerSettlement(SettleStatus Status, int? CustomerId);

public sealed record SubscriptionSettlement(SettleStatus Status, BillingSubscription? Subscription);

/// <summary>
/// Settles claims whose provider outcome is not known by re-reading Maxio by the reference that was sent.
/// Used in the failing write's own catch (SubscriptionBillingService) and by the background reconciler.
/// </summary>
public sealed class BillingClaimSettler
{
    /// <summary>Budget for one settle re-read; independent of the (possibly cancelled) request token.</summary>
    public static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(15);

    private readonly IBillingGateway _gateway;
    private readonly IBillingClaimStore _store;
    private readonly TimeProvider _clock;
    private readonly ILogger<BillingClaimSettler> _logger;

    public BillingClaimSettler(IBillingGateway gateway, IBillingClaimStore store, TimeProvider clock, ILogger<BillingClaimSettler> logger)
    {
        _gateway = gateway;
        _store = store;
        _clock = clock;
        _logger = logger;
    }

    public async Task<CustomerSettlement> SettleCustomerLinkAsync(BillingCustomerLink link, CancellationToken stoppingToken = default)
    {
        using var budget = NewSettleBudget(stoppingToken);
        int? customerId;
        try
        {
            customerId = await _gateway.FindCustomerIdAsync(link.CustomerReference, budget.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not settle billing customer {CustomerReference}; it stays Unknown.", link.CustomerReference);
            link.MarkUnknown(_clock.GetUtcNow());
            await _store.UpdateCustomerLinkAsync(link, CancellationToken.None);
            return new CustomerSettlement(SettleStatus.Unknown, null);
        }

        if (customerId is int id)
        {
            link.MarkCreated(id, _clock.GetUtcNow());
            await _store.UpdateCustomerLinkAsync(link, CancellationToken.None);
            _logger.LogInformation("Settled billing customer {CustomerReference}: Maxio customer {CustomerId}.", link.CustomerReference, id);
            return new CustomerSettlement(SettleStatus.Found, id);
        }

        await _store.DeleteCustomerLinkAsync(link.CustomerReference, CancellationToken.None);
        _logger.LogInformation("Settled billing customer {CustomerReference}: not created in Maxio; claim released.", link.CustomerReference);
        return new CustomerSettlement(SettleStatus.NotFound, null);
    }

    public async Task<SubscriptionSettlement> SettleSubscriptionClaimAsync(SubscriptionClaim claim, CancellationToken stoppingToken = default)
    {
        using var budget = NewSettleBudget(stoppingToken);
        var (status, subscription) = await ReReadSubscriptionAsync(claim, budget.Token);

        switch (status)
        {
            case SettleStatus.Found:
                claim.MarkCreated(subscription!.Id, subscription.State, _clock.GetUtcNow());
                await _store.UpdateSubscriptionClaimAsync(claim, CancellationToken.None);
                _logger.LogInformation("Settled subscription claim {ClaimKey}: Maxio subscription {SubscriptionId} ({State}).",
                    claim.ClaimKey, subscription.Id, subscription.State);
                break;

            case SettleStatus.NotFound:
                await _store.DeleteSubscriptionClaimAsync(claim.ClaimKey, CancellationToken.None);
                _logger.LogInformation("Settled subscription claim {ClaimKey}: not created in Maxio; claim released.", claim.ClaimKey);
                break;

            default:
                claim.MarkUnknown(_clock.GetUtcNow());
                await _store.UpdateSubscriptionClaimAsync(claim, CancellationToken.None);
                _logger.LogWarning("Could not settle subscription claim {ClaimKey}; it stays Unknown for the reconciler.", claim.ClaimKey);
                break;
        }

        return new SubscriptionSettlement(status, subscription);
    }

    /// <summary>
    /// FindSubscription by the reference we sent; if that read fails, ListCustomerSubscriptions matched on
    /// the reference. Only a successful read can say NotFound.
    /// </summary>
    private async Task<(SettleStatus, BillingSubscription?)> ReReadSubscriptionAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        try
        {
            var found = await _gateway.FindSubscriptionByReferenceAsync(claim.ClaimKey, cancellationToken);
            return found is null ? (SettleStatus.NotFound, null) : (SettleStatus.Found, found);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "FindSubscription failed while settling claim {ClaimKey}; trying the customer's subscription list.", claim.ClaimKey);
        }

        if (claim.BillingCustomerId is int customerId)
        {
            try
            {
                var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
                var match = subscriptions.FirstOrDefault(s => string.Equals(s.Reference, claim.ClaimKey, StringComparison.Ordinal));
                return match is null ? (SettleStatus.NotFound, null) : (SettleStatus.Found, match);
            }
            catch (Exception ex) when (ex is BillingException or OperationCanceledException)
            {
                _logger.LogWarning(ex, "ListCustomerSubscriptions failed while settling claim {ClaimKey}.", claim.ClaimKey);
            }
        }

        return (SettleStatus.Unknown, null);
    }

    private CancellationTokenSource NewSettleBudget(CancellationToken stoppingToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(SettleBudget);
        return budget;
    }
}
