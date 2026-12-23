using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Every create follows the same order: claim it in our store, check Maxio for what already exists, save the reference
/// about to be sent, send it once, record the result. A create whose answer is lost is looked up by its reference;
/// if that settles nothing the claim stays <see cref="BillingClaimStatus.Unknown"/> for a later request or
/// <see cref="BillingClaimSweeper"/>.
/// </summary>
internal sealed class SubscriptionBillingService(
    MaxioGateway gateway,
    BillingClaimStore claims,
    IUserEmailLookup emails,
    TimeProvider clock,
    ILogger<SubscriptionBillingService> logger) : ISubscriptionBillingService
{
    private static readonly TimeSpan _readBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan _subscribeBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _settleBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _claimPatience = TimeSpan.FromSeconds(10);

    /// <summary>How long after sending a create it may still surface at Maxio. Until then "not found" proves nothing.</summary>
    internal static readonly TimeSpan SettleWindow = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan[] _settleDelays = [TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        using var budget = Budget(_readBudget, cancellationToken);
        return await gateway.ListPlansAsync(budget.Token);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        using var budget = Budget(_readBudget, cancellationToken);

        var customerId = await gateway.FindCustomerAsync(CustomerReference(userName), budget.Token);
        if (customerId is null)
        {
            return [];
        }

        var subscriptions = await gateway.ListSubscriptionsAsync(customerId.Value, budget.Token);
        return subscriptions.OrderBy(s => s.IsEnded).ThenByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        var customerReference = CustomerReference(userName);

        using var budget = Budget(_subscribeBudget, CancellationToken.None);

        SubscriptionPlan plan;
        using (var untilClaimed = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, cancellationToken))
        {
            plan = await FindOfferedPlanAsync(planHandle, untilClaimed.Token);
        }

        // From here on the caller hanging up must not interrupt a half-finished enrolment, so its token is not used.
        var email = await emails.GetEmailAsync(userName);

        var claimId = $"subscription:{Hash($"{customerReference}\n{planHandle}")}";
        var claim = await claims.AcquireAsync(claimId, BillingClaimKind.Subscription, _claimPatience, budget.Token);
        if (claim is null)
        {
            logger.LogInformation("Subscription claim {ClaimId} is still held by another request", claimId);
            return new SubscribeResult(SubscribeOutcome.Processing, null);
        }

        try
        {
            return await SubscribeUnderClaimAsync(claim, customerReference, email, plan, budget.Token);
        }
        catch (Exception)
        {
            // Nothing of ours is in flight: either no create was sent or Maxio refused it.
            await GiveUpAsync(claim);
            throw;
        }
    }

    private async Task<SubscriptionPlan> FindOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var offered = await gateway.ListPlansAsync(cancellationToken);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        throw offered.IsTruncated
            ? new BillingProviderException(BillingFailure.Unavailable, "The subscription plan could not be verified.")
            : new SubscriptionPlanNotFoundException(planHandle);
    }

    private async Task<SubscribeResult> SubscribeUnderClaimAsync(
        BillingClaim claim, string customerReference, string email, SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        var customerId = await EnsureCustomerAsync(customerReference, email, cancellationToken);
        var subscriptions = await gateway.ListSubscriptionsAsync(customerId, cancellationToken);
        var existing = subscriptions.FirstOrDefault(s => !s.IsEnded && string.Equals(s.PlanHandle, plan.Handle, StringComparison.Ordinal));

        if (existing is null && claim.ProviderReference is not null)
        {
            // The list may lag behind, or an earlier create may only now have surfaced.
            var earlier = await gateway.FindSubscriptionAsync(claim.ProviderReference, cancellationToken);
            if (earlier is { IsEnded: false })
            {
                existing = earlier;
            }
            else if (earlier is null && IsStillSettling(claim))
            {
                await claims.TryUpdateAsync(claim, c => c.Suspend());
                return new SubscribeResult(SubscribeOutcome.Processing, null);
            }
        }

        if (existing is not null)
        {
            await CompleteAsync(claim, existing.Id, existing.Reference);
            logger.LogInformation("Reused Maxio subscription {SubscriptionId} for claim {ClaimId}", existing.Id, claim.Id);
            return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, existing);
        }

        var reference = NextReference($"{customerReference}-{plan.Handle}-", subscriptions);
        if (!await claims.TryUpdateAsync(claim, c => c.MarkSending(reference, clock.GetUtcNow())))
        {
            throw new BillingProviderException(BillingFailure.Unavailable, "The subscription is being processed by another request.");
        }

        CustomerSubscription? created;
        try
        {
            created = await gateway.CreateSubscriptionAsync(customerId, plan, reference, cancellationToken);
        }
        catch (BillingProviderException ex) when (ex.Failure is BillingFailure.OutcomeUnknown or BillingFailure.Rejected)
        {
            // A refusal is looked up too: Maxio may be refusing the reference because an earlier create took effect.
            created = await SettleAsync(
                token => gateway.FindSubscriptionAsync(reference, token),
                attempts: ex.Failure is BillingFailure.OutcomeUnknown ? _settleDelays.Length : 1);

            if (created is null && ex.Failure is BillingFailure.Rejected)
            {
                claim.ForgetWrite();
                throw;
            }
        }
        catch (BillingProviderException)
        {
            claim.ForgetWrite();
            throw;
        }

        if (created is null)
        {
            await claims.TryUpdateAsync(claim, c => c.Suspend());
            logger.LogWarning("Outcome of creating Maxio subscription {Reference} is unknown; claim {ClaimId} is left to be settled", reference, claim.Id);
            return new SubscribeResult(SubscribeOutcome.Processing, null);
        }

        if (created.IsEnded)
        {
            claim.ForgetWrite();
            throw new BillingProviderException(BillingFailure.Rejected, "The billing system could not activate the subscription.");
        }

        await CompleteAsync(claim, created.Id, reference);
        logger.LogInformation("Created Maxio subscription {SubscriptionId} with reference {Reference}", created.Id, reference);
        return new SubscribeResult(SubscribeOutcome.Created, created);
    }

    private async Task<int> EnsureCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        if (await gateway.FindCustomerAsync(reference, cancellationToken) is int knownId)
        {
            return knownId;
        }

        // A separate claim: a new shopper may be subscribing to two different plans at once.
        var claim = await claims.AcquireAsync($"customer:{reference}", BillingClaimKind.Customer, _claimPatience, cancellationToken)
            ?? throw new BillingProviderException(BillingFailure.Unavailable, "The billing account is still being set up. Try again shortly.");

        try
        {
            var customerId = await gateway.FindCustomerAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(claim, reference, email, cancellationToken);

            await CompleteAsync(claim, customerId, reference);
            return customerId;
        }
        catch (BillingProviderException ex) when (ex.Failure is BillingFailure.OutcomeUnknown)
        {
            // Maxio allows one customer per reference, so trying again later cannot create a second one.
            await claims.TryUpdateAsync(claim, c => c.Suspend());
            logger.LogWarning("Outcome of creating Maxio customer {Reference} is unknown; claim {ClaimId} is left to be settled", reference, claim.Id);
            throw new BillingProviderException(BillingFailure.Unavailable, "The billing account could not be set up. Try again shortly.", ex);
        }
        catch (Exception)
        {
            await GiveUpAsync(claim);
            throw;
        }
    }

    private async Task<int> CreateCustomerAsync(BillingClaim claim, string reference, string email, CancellationToken cancellationToken)
    {
        if (!await claims.TryUpdateAsync(claim, c => c.MarkSending(reference, clock.GetUtcNow())))
        {
            throw new BillingProviderException(BillingFailure.Unavailable, "The billing account is still being set up. Try again shortly.");
        }

        try
        {
            var customerId = await gateway.CreateCustomerAsync(reference, email, cancellationToken);
            logger.LogInformation("Created Maxio customer {CustomerId} with reference {Reference}", customerId, reference);
            return customerId;
        }
        catch (BillingProviderException ex) when (ex.Failure is BillingFailure.OutcomeUnknown or BillingFailure.Rejected)
        {
            // Refused may mean the reference is taken: another host, or an earlier create, got there first.
            var settledId = await SettleAsync(
                token => gateway.FindCustomerAsync(reference, token),
                attempts: ex.Failure is BillingFailure.OutcomeUnknown ? _settleDelays.Length : 1);

            if (settledId is not null)
            {
                return settledId.Value;
            }

            if (ex.Failure is BillingFailure.Rejected)
            {
                claim.ForgetWrite();
            }

            throw;
        }
        catch (BillingProviderException)
        {
            claim.ForgetWrite();
            throw;
        }
    }

    /// <summary>Looks for a create whose answer was lost. Null when it is still not known to exist.</summary>
    private async Task<T?> SettleAsync<T>(Func<CancellationToken, Task<T?>> find, int attempts)
    {
        // Its own budget: the request's may be what ran out.
        using var budget = Budget(_settleBudget, CancellationToken.None);

        for (var attempt = 0; attempt < attempts && !budget.IsCancellationRequested; attempt++)
        {
            await Task.Delay(_settleDelays[attempt], clock, CancellationToken.None);

            try
            {
                var found = await find(budget.Token);
                if (found is not null)
                {
                    return found;
                }
            }
            catch (BillingProviderException)
            {
                // Logged by the gateway. Still unknown.
            }
        }

        return default;
    }

    /// <summary>Settles creates whose outcome was lost and claims whose holder died.</summary>
    internal async Task SettleAbandonedClaimsAsync(CancellationToken cancellationToken)
    {
        foreach (var abandoned in await claims.ListAbandonedAsync(max: 50, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!await claims.TryUpdateAsync(abandoned, c => c.TakeOver(clock.GetUtcNow(), BillingClaimStore.Lease)))
            {
                continue;
            }

            try
            {
                await SettleAbandonedClaimAsync(abandoned);
            }
            catch (BillingProviderException)
            {
                // Logged by the gateway. Try again on the next sweep.
                await GiveUpAsync(abandoned);
            }
        }
    }

    private async Task SettleAbandonedClaimAsync(BillingClaim claim)
    {
        if (!claim.HasUnsettledWrite)
        {
            await GiveUpAsync(claim);
            return;
        }

        using var budget = Budget(_settleBudget, CancellationToken.None);
        var reference = claim.ProviderReference!;
        var providerId = claim.Kind is BillingClaimKind.Customer
            ? await gateway.FindCustomerAsync(reference, budget.Token)
            : (await gateway.FindSubscriptionAsync(reference, budget.Token))?.Id;

        if (providerId is not null)
        {
            await CompleteAsync(claim, providerId.Value, reference);
            logger.LogInformation("Settled claim {ClaimId}: Maxio record {ProviderId} exists", claim.Id, providerId);
        }
        else if (IsStillSettling(claim))
        {
            await claims.TryUpdateAsync(claim, c => c.Suspend());
        }
        else
        {
            await claims.ReleaseAsync(claim);
            logger.LogWarning("Settled claim {ClaimId}: the create never took effect at Maxio", claim.Id);
        }
    }

    private bool IsStillSettling(BillingClaim claim) =>
        claim.HasUnsettledWrite && clock.GetUtcNow() - claim.SentAt < SettleWindow;

    private async Task CompleteAsync(BillingClaim claim, int providerId, string? reference)
    {
        try
        {
            await claims.TryUpdateAsync(claim, c => c.Complete(providerId, reference));
        }
        catch (Exception ex)
        {
            // Maxio has the record, so the caller succeeded. The lease runs out and the claim is settled from there.
            logger.LogError(ex, "Could not record Maxio id {ProviderId} on claim {ClaimId}", providerId, claim.Id);
        }
    }

    /// <summary>Lets go of a claim after a failure, keeping what earlier attempts established.</summary>
    private async Task GiveUpAsync(BillingClaim claim)
    {
        try
        {
            if (claim.ProviderId is not null || claim.HasUnsettledWrite)
            {
                await claims.TryUpdateAsync(claim, c => c.Suspend());
            }
            else
            {
                await claims.ReleaseAsync(claim);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not release claim {ClaimId}; it becomes available when its lease runs out", claim.Id);
        }
    }

    /// <summary>
    /// A fresh reference for each subscription to the plan, numbered from what Maxio holds. Deterministic, so two
    /// hosts racing past the claim would still send the same one.
    /// </summary>
    private static string NextReference(string prefix, IEnumerable<CustomerSubscription> subscriptions)
    {
        var highest = subscriptions
            .Where(s => s.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .Select(s => int.TryParse(s.Reference![prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

        return $"{prefix}{(highest + 1).ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Identifies the shopper at Maxio. Derived from the user name, the only identity in the token, and hashed because
    /// references travel in URLs. Case-insensitive like the user name itself.
    /// </summary>
    internal static string CustomerReference(string userName)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        return $"eshop-{Hash(userName.Trim().ToUpperInvariant())}";
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..40].ToLowerInvariant();

    private static CancellationTokenSource Budget(TimeSpan budget, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(budget);
        return source;
    }
}
