using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The Subscribe flow. Every write to Maxio follows one order: claim (local primary-key insert) → SDK call →
/// record the result. A write whose answer is lost is settled by re-reading Maxio by the reference it carried.
/// </summary>
public sealed class SubscriptionService
{
    /// <summary>Subscription states that count as "already subscribed" when deciding not to create another.</summary>
    private static readonly HashSet<string> LiveStates = new(StringComparer.Ordinal)
    {
        "active", "trialing", "pending", "assessing", "soft_failure", "past_due", "awaiting_signup", "paused", "on_hold", "trial_ended", "unpaid",
    };

    private readonly MaxioBillingGateway _gateway;
    private readonly SubscriptionPlanCatalog _catalog;
    private readonly BillingClaimStore _store;
    private readonly TimeProvider _clock;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioBillingGateway gateway,
        SubscriptionPlanCatalog catalog,
        BillingClaimStore store,
        TimeProvider clock,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _catalog = catalog;
        _store = store;
        _clock = clock;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>
    /// The Maxio customer reference for an eShopOnWeb user: deterministic (same user → same reference, across
    /// restarts and in-memory database resets), and free of personal data.
    /// </summary>
    public static string CustomerReferenceFor(string userName)
    {
        var normalized = userName.Trim().ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken) => _catalog.GetPlansAsync(cancellationToken);

    // ======================================================================== Subscribe

    public async Task<SubscribeResult> SubscribeAsync(BillingUser user, string planHandle, string? firstName, string? lastName, CancellationToken cancellationToken)
    {
        // Invariant: the handle must be one this family's listing offers (not merely a product on the site).
        var plan = await _catalog.ResolvePlanAsync(planHandle, cancellationToken);

        // The site's invoicing architecture decides the collection method; read (and cache) it before any claim or write.
        await _gateway.GetInvoiceCollectionMethodAsync(cancellationToken);

        var customerReference = CustomerReferenceFor(user.UserName);
        var customerId = await EnsureCustomerAsync(user, customerReference, firstName, lastName, cancellationToken);

        // At most two passes: a stale/unknown claim that settles as "nothing was created" is released and retried once.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new SubscriptionClaim(customerReference, plan.Handle, NewSubscriptionReference(), _clock.GetUtcNow());

            // CLAIM — the store refuses a second claim for the same user + plan.
            if (!await _store.TryClaimAsync(claim, cancellationToken))
            {
                var existing = await _store.FindSubscriptionClaimAsync(customerReference, plan.Handle, cancellationToken);
                if (existing is null)
                {
                    continue; // released between our insert and our read; claim again
                }

                var resolved = await ResolveExistingClaimAsync(existing, customerId, cancellationToken);
                if (resolved is not null)
                {
                    return resolved;
                }

                continue; // settled as "never created" and released: claim again
            }

            return await CreateClaimedSubscriptionAsync(claim, customerId, plan, cancellationToken);
        }

        throw new DuplicateException("A subscription request for this plan is already being processed. Please retry shortly.");
    }

    private async Task<SubscribeResult> CreateClaimedSubscriptionAsync(SubscriptionClaim claim, int customerId, SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        // Our claim store can be empty while Maxio already holds the subscription (in-memory database restart,
        // a new instance). Reuse a live subscription to the same plan instead of creating a second one.
        BillingSubscription? already;
        try
        {
            var current = await _gateway.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
            already = current
                .Where(s => s.PlanHandle == plan.Handle && s.State is not null && LiveStates.Contains(s.State))
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefault();
        }
        catch (Exception)
        {
            await _store.ReleaseAsync(claim); // nothing was written to Maxio yet
            throw;
        }

        if (already is not null)
        {
            claim.Record(already.Id, already.Reference, _clock.GetUtcNow());
            await _store.SaveAsync();
            _logger.LogInformation("Customer {CustomerReference} already has subscription {SubscriptionId} to {PlanHandle}; not creating another.",
                claim.CustomerReference, already.Id, plan.Handle);
            return new SubscribeResult(SubscribeOutcome.Existing, already, claim.SubscriptionReference);
        }

        // SDK CALL — sent once; Maxio never sees a second send of this write.
        BillingSubscription created;
        try
        {
            created = await _gateway.CreateSubscriptionAsync(customerId, plan.Handle, claim.SubscriptionReference);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            // The subscription may exist. Settle it here, by the reference we sent, before answering.
            _logger.LogWarning(ex, "CreateSubscription outcome unknown for reference {SubscriptionReference}; settling.", claim.SubscriptionReference);
            return await SettleSubscriptionClaimAsync(claim, customerId)
                ?? throw new BillingException(BillingErrorKind.Unavailable,
                    "The subscription could not be created because the billing service did not respond. No subscription was created; please try again.", ex);
        }
        catch (Exception)
        {
            // Maxio refused (e.g. 422) or the request never reached it: nothing was created. Release the claim.
            await _store.ReleaseAsync(claim);
            throw;
        }

        // RECORD
        claim.Record(created.Id, created.Reference, _clock.GetUtcNow());
        await _store.SaveAsync();
        return new SubscribeResult(SubscribeOutcome.Created, created, claim.SubscriptionReference);
    }

    /// <summary>A second subscribe for the same user + plan: return what the first one produced, or refuse while it is in flight.</summary>
    private async Task<SubscribeResult?> ResolveExistingClaimAsync(SubscriptionClaim existing, int customerId, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        switch (existing.State)
        {
            case BillingClaimState.Recorded:
            {
                var current = await _gateway.FindSubscriptionByReferenceAsync(existing.SubscriptionReference, cancellationToken);
                if (current is not null)
                {
                    return new SubscribeResult(SubscribeOutcome.Existing, current, existing.SubscriptionReference);
                }

                // Recorded locally but gone at Maxio (deleted out of band): forget it and subscribe afresh.
                _logger.LogWarning("Recorded subscription {SubscriptionReference} no longer exists at Maxio; releasing the claim.", existing.SubscriptionReference);
                await _store.ReleaseAsync(existing);
                return null;
            }

            case BillingClaimState.Claimed when !existing.IsStale(now, _settings.ClaimLease):
                // The first request is still talking to Maxio. Refusing is what stops the duplicate.
                throw new DuplicateException("A subscription request for this plan is already being processed. Please retry shortly.");

            default:
            {
                // Unknown, or a claim abandoned mid-flight: settle it against Maxio before doing anything else.
                existing.Reclaim(now);
                await _store.SaveAsync();
                var settled = await SettleSubscriptionClaimAsync(existing, customerId);
                if (settled is null)
                {
                    return null; // Maxio has nothing for this reference: the claim was released; subscribe afresh
                }

                return settled.Outcome == SubscribeOutcome.Created ? settled with { Outcome = SubscribeOutcome.Existing } : settled;
            }
        }
    }

    /// <summary>
    /// Settles a subscription claim whose create may or may not have landed, by re-reading Maxio by the
    /// reference the create carried. Returns the result, or null when Maxio holds nothing for it (the claim
    /// is released). If Maxio cannot be read either, the claim is left <see cref="BillingClaimState.Unknown"/>
    /// and settled by the next subscribe or my-subscriptions call for this user.
    /// </summary>
    private async Task<SubscribeResult?> SettleSubscriptionClaimAsync(SubscriptionClaim claim, int customerId)
    {
        BillingSubscription? found;
        try
        {
            found = await _gateway.FindSubscriptionByReferenceAsync(claim.SubscriptionReference, CancellationToken.None, reconcile: true);
        }
        catch (BillingException findFailure)
        {
            _logger.LogWarning(findFailure, "FindSubscription failed while settling {SubscriptionReference}; trying the customer's list.", claim.SubscriptionReference);
            try
            {
                var all = await _gateway.ListCustomerSubscriptionsAsync(customerId, CancellationToken.None, reconcile: true);
                found = all.FirstOrDefault(s => s.Reference == claim.SubscriptionReference);
            }
            catch (BillingException listFailure)
            {
                claim.MarkUnknown(_clock.GetUtcNow());
                await _store.SaveAsync();
                _logger.LogError(listFailure, "Subscription {SubscriptionReference} outcome is still unknown; it will be settled on the next request.", claim.SubscriptionReference);
                return new SubscribeResult(SubscribeOutcome.Pending, null, claim.SubscriptionReference);
            }
        }

        if (found is null)
        {
            await _store.ReleaseAsync(claim);
            _logger.LogWarning("Subscription {SubscriptionReference} was not created at Maxio; claim released.", claim.SubscriptionReference);
            return null;
        }

        claim.Record(found.Id, found.Reference, _clock.GetUtcNow());
        await _store.SaveAsync();
        _logger.LogInformation("Subscription {SubscriptionReference} settled as Maxio subscription {SubscriptionId}.", claim.SubscriptionReference, found.Id);
        return new SubscribeResult(SubscribeOutcome.Created, found, claim.SubscriptionReference);
    }

    // ======================================================================== Customer

    /// <summary>
    /// Ensures a Maxio customer exists for the user and returns its id. Idempotent: the local claim stops a
    /// concurrent second create, and Maxio's unique customer reference backs it up across instances/restarts.
    /// </summary>
    private async Task<int> EnsureCustomerAsync(BillingUser user, string customerReference, string? firstName, string? lastName, CancellationToken cancellationToken)
    {
        var link = new BillingCustomer(customerReference, user.UserName, _clock.GetUtcNow());

        // CLAIM
        if (!await _store.TryClaimAsync(link, cancellationToken))
        {
            link = await WaitForExistingCustomerLinkAsync(customerReference, cancellationToken);
            if (link.State == BillingClaimState.Recorded && link.ProviderCustomerId is { } recordedId)
            {
                return recordedId;
            }

            // Unknown, or abandoned mid-flight: take it over and settle below (lookup before any create).
            link.Reclaim(_clock.GetUtcNow());
            await _store.SaveAsync();
        }

        var writeAttempted = false;
        try
        {
            // Maxio may already hold this customer (another instance, an earlier run): look it up first.
            var customer = await _gateway.FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (customer is null)
            {
                writeAttempted = true;
                var (first, last) = CustomerNames(user, firstName, lastName);
                customer = await _gateway.CreateCustomerAsync(customerReference, user.Email, first, last); // SDK CALL — sent once
            }

            // RECORD
            link.Record(customer.Id, _clock.GetUtcNow());
            await _store.SaveAsync();
            return customer.Id;
        }
        catch (BillingException ex) when (writeAttempted && (ex.OutcomeUnknown || ex.Kind == BillingErrorKind.Rejected))
        {
            // Unknown outcome — or a 422 that may be Maxio refusing a reference that already exists.
            // Settle by the unique reference before answering.
            BillingCustomerRecord? found;
            try
            {
                found = await _gateway.FindCustomerByReferenceAsync(customerReference, CancellationToken.None, reconcile: true);
            }
            catch (BillingException readFailure)
            {
                link.MarkUnknown(_clock.GetUtcNow());
                await _store.SaveAsync();
                _logger.LogError(readFailure, "Customer {CustomerReference} outcome unknown; it will be settled on the next request.", customerReference);
                throw new BillingException(BillingErrorKind.Unavailable,
                    "Your billing account is still being set up. Please retry shortly.", ex, outcomeUnknown: true);
            }

            if (found is not null)
            {
                link.Record(found.Id, _clock.GetUtcNow());
                await _store.SaveAsync();
                _logger.LogInformation("Customer {CustomerReference} settled as Maxio customer {CustomerId}.", customerReference, found.Id);
                return found.Id;
            }

            await _store.ReleaseAsync(link);
            throw;
        }
        catch (Exception)
        {
            // Nothing was written to Maxio (the lookup failed, or the create was definitely refused): release.
            await _store.ReleaseAsync(link);
            throw;
        }
    }

    /// <summary>
    /// Another request holds the customer claim. Give it a moment to finish (a double-click lands here), then
    /// either use its result, take over an abandoned/unknown claim, or refuse.
    /// </summary>
    private async Task<BillingCustomer> WaitForExistingCustomerLinkAsync(string customerReference, CancellationToken cancellationToken)
    {
        var deadline = _clock.GetUtcNow() + TimeSpan.FromSeconds(5);
        while (true)
        {
            var existing = await _store.FindCustomerAsync(customerReference, cancellationToken);
            if (existing is null)
            {
                throw new DuplicateException("Your billing account is being set up by another request. Please retry.");
            }

            var now = _clock.GetUtcNow();
            if (existing.State != BillingClaimState.Claimed || existing.IsStale(now, _settings.ClaimLease))
            {
                return existing;
            }

            if (now >= deadline)
            {
                throw new DuplicateException("Your billing account is being set up by another request. Please retry shortly.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), _clock, cancellationToken);
            await _store.ReloadAsync(existing, cancellationToken);
        }
    }

    private static (string First, string Last) CustomerNames(BillingUser user, string? firstName, string? lastName)
    {
        var first = string.IsNullOrWhiteSpace(firstName) ? null : firstName.Trim();
        var last = string.IsNullOrWhiteSpace(lastName) ? null : lastName.Trim();
        if (first is not null && last is not null)
        {
            return (first, last);
        }

        // eShopOnWeb accounts carry no name: fall back to the e-mail local part, which Maxio accepts.
        var localPart = user.Email.Split('@')[0];
        return (first ?? (string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart), last ?? "Customer");
    }

    private static string NewSubscriptionReference() => "eshop-sub-" + Guid.NewGuid().ToString("N");

    // ======================================================================== My subscriptions

    public async Task<MySubscriptionsResult> GetMySubscriptionsAsync(BillingUser user, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReferenceFor(user.UserName);

        var link = await _store.FindCustomerAsync(customerReference, cancellationToken);
        int? customerId = link is { State: BillingClaimState.Recorded } ? link.ProviderCustomerId : null;
        if (customerId is null)
        {
            // No local record (fresh in-memory database, another instance): Maxio is the system of record.
            customerId = (await _gateway.FindCustomerByReferenceAsync(customerReference, cancellationToken))?.Id;
        }

        if (customerId is null)
        {
            return new MySubscriptionsResult(Array.Empty<BillingSubscription>(), 0);
        }

        // Settle any subscribe whose outcome was lost, before reporting.
        var pending = 0;
        foreach (var claim in await _store.ListUnsettledSubscriptionClaimsAsync(customerReference, cancellationToken))
        {
            if (claim.State == BillingClaimState.Claimed && !claim.IsStale(_clock.GetUtcNow(), _settings.ClaimLease))
            {
                pending++; // still in flight in another request
                continue;
            }

            var settled = await SettleSubscriptionClaimAsync(claim, customerId.Value);
            if (settled?.Outcome == SubscribeOutcome.Pending)
            {
                pending++;
            }
        }

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customerId.Value, cancellationToken);
        return new MySubscriptionsResult(subscriptions.OrderByDescending(s => s.CreatedAt).ToList(), pending);
    }
}
