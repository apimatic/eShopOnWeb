using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum SubscribeOutcome
{
    /// <summary>This request created the subscription.</summary>
    Created,

    /// <summary>The user already had a subscription to this plan; it is returned instead of creating another.</summary>
    AlreadySubscribed,

    /// <summary>Maxio received the request but did not confirm it; the claim is Unknown and is being settled automatically.</summary>
    PendingConfirmation
}

public sealed record SubscribeResult(SubscribeOutcome Outcome, BillingPlan Plan, BillingSubscription? Subscription);

public interface ISubscriptionBillingService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken);
}

/// <summary>
/// The subscribe flow: validate the plan against the configured family's listing, ensure exactly one
/// Maxio customer per eShop user, enroll exactly one subscription per user per plan.
/// Every write follows claim → SDK call → record; the claim is a primary-key insert in CatalogContext.
/// </summary>
public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Total budget for one PublicApi request, across every Maxio call it makes.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(45);

    /// <summary>A Pending claim older than this was abandoned (crash) and may be settled by others.</summary>
    public static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromSeconds(60);
    private const string CatalogCacheKey = "billing:plan-catalog";
    private const int MaxClaimAttempts = 3;

    private readonly IBillingGateway _gateway;
    private readonly IBillingClaimStore _store;
    private readonly BillingClaimSettler _settler;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _clock;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        IBillingGateway gateway,
        IBillingClaimStore store,
        BillingClaimSettler settler,
        UserManager<ApplicationUser> users,
        IMemoryCache cache,
        TimeProvider clock,
        ILogger<SubscriptionBillingService> logger)
    {
        _gateway = gateway;
        _store = store;
        _settler = settler;
        _users = users;
        _cache = cache;
        _clock = clock;
        _logger = logger;
    }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        BoundedAsync(cancellationToken, budget => GetCatalogAsync(useCache: true, budget));

    public Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken) =>
        BoundedAsync(cancellationToken, budget => SubscribeCoreAsync(userName, planHandle, budget));

    public Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken) =>
        BoundedAsync(cancellationToken, async budget =>
        {
            var customerReference = BillingIdentity.CustomerReferenceFor(userName);

            // Fast path: the customer id recorded in this run. Maxio stays the system of record, so a
            // lost local store (in-memory restart) falls back to the lookup by reference.
            var link = await _store.GetCustomerLinkAsync(customerReference, budget);
            var customerId = link is { Status: BillingClaimStatus.Created, BillingCustomerId: int known }
                ? known
                : await _gateway.FindCustomerIdAsync(customerReference, budget);

            if (customerId is not int id)
            {
                return (IReadOnlyList<BillingSubscription>)Array.Empty<BillingSubscription>();
            }

            var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(id, budget);
            return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
        });

    private async Task<SubscribeResult> SubscribeCoreAsync(string userName, string? planHandle, CancellationToken budget)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(StatusCodes.Status400BadRequest, "planHandle is required.");
        }

        var plan = await ResolvePlanAsync(planHandle.Trim(), budget);

        var user = await _users.FindByNameAsync(userName)
            ?? throw new BillingException(StatusCodes.Status401Unauthorized, "The authenticated user does not exist.");
        var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email;

        var customerReference = BillingIdentity.CustomerReferenceFor(userName);
        var customerId = await EnsureCustomerAsync(customerReference, userName, email, budget);
        return await EnrollAsync(plan, customerReference, customerId, budget);
    }

    /// <summary>
    /// Cross-operation invariant: the plan handle must be one the configured family's listing returned.
    /// </summary>
    private async Task<BillingPlan> ResolvePlanAsync(string planHandle, CancellationToken budget)
    {
        var catalog = await GetCatalogAsync(useCache: true, budget);
        var plan = FindPlan(catalog, planHandle);
        if (plan is null)
        {
            // The cached listing may predate a newly added plan: confirm against a fresh listing.
            catalog = await GetCatalogAsync(useCache: false, budget);
            plan = FindPlan(catalog, planHandle);
        }

        if (plan is null)
        {
            if (catalog.IsPartial)
            {
                throw new BillingException(StatusCodes.Status502BadGateway,
                    "The subscription plan catalog could not be read completely. Try again later.");
            }

            throw new BillingException(StatusCodes.Status400BadRequest, "The requested plan is not an available subscription plan.");
        }

        if (plan.RequiresPaymentMethod == true)
        {
            throw new BillingException(StatusCodes.Status422UnprocessableEntity,
                "This plan requires a payment method, which this API does not collect.");
        }

        return plan;
    }

    private static BillingPlan? FindPlan(PlanCatalog catalog, string planHandle) =>
        catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

    private async Task<PlanCatalog> GetCatalogAsync(bool useCache, CancellationToken budget)
    {
        if (useCache && _cache.TryGetValue(CatalogCacheKey, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var catalog = await _gateway.ListPlansAsync(budget);
        if (!catalog.IsPartial)
        {
            _cache.Set(CatalogCacheKey, catalog, CatalogCacheDuration);
        }
        return catalog;
    }

    /// <summary>Claim → ReadCustomerByReference / CreateCustomer → record. Returns the Maxio customer id.</summary>
    private async Task<int> EnsureCustomerAsync(string customerReference, string userName, string email, CancellationToken budget)
    {
        for (var attempt = 0; attempt < MaxClaimAttempts; attempt++)
        {
            var link = new BillingCustomerLink(customerReference, userName, _clock.GetUtcNow());
            if (await _store.TryInsertCustomerLinkAsync(link, budget))
            {
                return await CreateOrAdoptCustomerAsync(link, email, budget);
            }

            // Claim refused: another request holds (or held) it.
            var existing = await _store.GetCustomerLinkAsync(customerReference, budget);
            if (existing is null)
            {
                continue; // released in the meantime — claim again
            }

            if (existing.Status == BillingClaimStatus.Created && existing.BillingCustomerId is int id)
            {
                return id;
            }

            if (existing.Status == BillingClaimStatus.Pending && !IsStale(existing.UpdatedAt))
            {
                _logger.LogWarning("Billing customer claim {CustomerReference} refused: another request is creating it.", customerReference);
                throw InProgress();
            }

            var settlement = await _settler.SettleCustomerLinkAsync(existing, budget);
            switch (settlement.Status)
            {
                case SettleStatus.Found:
                    return settlement.CustomerId!.Value;
                case SettleStatus.NotFound:
                    continue; // nothing landed — the claim was released; take it ourselves
                default:
                    throw ConfirmationPending("your billing account");
            }
        }

        throw InProgress();
    }

    private async Task<int> CreateOrAdoptCustomerAsync(BillingCustomerLink link, string email, CancellationToken budget)
    {
        int? existingId;
        try
        {
            // Adopt a customer created by an earlier run (claims are lost when the in-memory store restarts).
            existingId = await _gateway.FindCustomerIdAsync(link.CustomerReference, budget);
        }
        catch
        {
            await _store.DeleteCustomerLinkAsync(link.CustomerReference, CancellationToken.None);
            throw;
        }

        int customerId;
        if (existingId is int found)
        {
            customerId = found;
        }
        else
        {
            var (firstName, lastName) = BillingIdentity.NamesFor(email);
            try
            {
                customerId = await _gateway.CreateCustomerAsync(
                    new NewBillingCustomer(link.CustomerReference, firstName, lastName, email), budget);
            }
            catch (BillingOutcomeUnknownException)
            {
                // The create may have landed: settle by re-reading the reference we sent, never report failure blindly.
                var settlement = await _settler.SettleCustomerLinkAsync(link);
                return settlement.Status switch
                {
                    SettleStatus.Found => settlement.CustomerId!.Value,
                    SettleStatus.NotFound => throw new BillingException(StatusCodes.Status503ServiceUnavailable,
                        "The billing provider could not create your billing account. Try again."),
                    _ => throw ConfirmationPending("your billing account"),
                };
            }
            catch (BillingRejectedException)
            {
                // Maxio allows one customer per reference: a rejection may mean it already exists.
                var settlement = await _settler.SettleCustomerLinkAsync(link);
                if (settlement.Status == SettleStatus.Found)
                {
                    return settlement.CustomerId!.Value;
                }
                if (settlement.Status == SettleStatus.Unknown)
                {
                    await _store.DeleteCustomerLinkAsync(link.CustomerReference, CancellationToken.None);
                }
                throw;
            }
            catch
            {
                await _store.DeleteCustomerLinkAsync(link.CustomerReference, CancellationToken.None);
                throw;
            }
        }

        link.MarkCreated(customerId, _clock.GetUtcNow());
        await _store.UpdateCustomerLinkAsync(link, CancellationToken.None);
        _logger.LogInformation("Billing customer {CustomerReference} linked to Maxio customer {CustomerId}.", link.CustomerReference, customerId);
        return customerId;
    }

    /// <summary>Claim → FindSubscription / CreateSubscription → record.</summary>
    private async Task<SubscribeResult> EnrollAsync(BillingPlan plan, string customerReference, int customerId, CancellationToken budget)
    {
        var claimKey = BillingIdentity.SubscriptionClaimKeyFor(customerReference, plan.Handle);

        for (var attempt = 0; attempt < MaxClaimAttempts; attempt++)
        {
            var claim = new SubscriptionClaim(claimKey, customerReference, plan.Handle, _clock.GetUtcNow());
            claim.AttachCustomer(customerId, _clock.GetUtcNow());
            if (await _store.TryInsertSubscriptionClaimAsync(claim, budget))
            {
                return await CreateOrAdoptSubscriptionAsync(claim, plan, customerId, budget);
            }

            // Claim refused: this user already subscribed (or is subscribing) to this plan.
            var existing = await _store.GetSubscriptionClaimAsync(claimKey, budget);
            if (existing is null)
            {
                continue;
            }

            if (existing.Status == BillingClaimStatus.Created && existing.BillingSubscriptionId is int subscriptionId)
            {
                _logger.LogWarning("Subscription claim {ClaimKey} refused: already subscribed (Maxio subscription {SubscriptionId}).", claimKey, subscriptionId);
                var current = await _gateway.ReadSubscriptionAsync(subscriptionId, budget);
                if (current is not null)
                {
                    return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, plan, current);
                }

                // Maxio no longer has the recorded subscription (e.g. removed by an operator): the local
                // record is stale, so release it and claim again.
                _logger.LogWarning("Maxio subscription {SubscriptionId} recorded for claim {ClaimKey} no longer exists; releasing the claim.", subscriptionId, claimKey);
                await _store.DeleteSubscriptionClaimAsync(claimKey, CancellationToken.None);
                continue;
            }

            if (existing.Status == BillingClaimStatus.Pending && !IsStale(existing.UpdatedAt))
            {
                _logger.LogWarning("Subscription claim {ClaimKey} refused: another request is creating it.", claimKey);
                throw InProgress();
            }

            var settlement = await _settler.SettleSubscriptionClaimAsync(existing, budget);
            switch (settlement.Status)
            {
                case SettleStatus.Found:
                    return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, plan, settlement.Subscription);
                case SettleStatus.NotFound:
                    continue;
                default:
                    return new SubscribeResult(SubscribeOutcome.PendingConfirmation, plan, null);
            }
        }

        throw InProgress();
    }

    private async Task<SubscribeResult> CreateOrAdoptSubscriptionAsync(SubscriptionClaim claim, BillingPlan plan, int customerId, CancellationToken budget)
    {
        BillingSubscription? existing;
        try
        {
            // Adopt a subscription created by an earlier run under the same deterministic reference.
            existing = await _gateway.FindSubscriptionByReferenceAsync(claim.ClaimKey, budget);
        }
        catch
        {
            await _store.DeleteSubscriptionClaimAsync(claim.ClaimKey, CancellationToken.None);
            throw;
        }

        if (existing is not null)
        {
            await RecordSubscriptionAsync(claim, existing);
            return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, plan, existing);
        }

        BillingSubscription created;
        try
        {
            created = await _gateway.CreateSubscriptionAsync(customerId, plan.Handle, claim.ClaimKey, budget);
        }
        catch (BillingOutcomeUnknownException)
        {
            // The create may have landed: settle by re-reading the reference we sent.
            var settlement = await _settler.SettleSubscriptionClaimAsync(claim);
            return settlement.Status switch
            {
                SettleStatus.Found => new SubscribeResult(SubscribeOutcome.Created, plan, settlement.Subscription),
                SettleStatus.NotFound => throw new BillingException(StatusCodes.Status503ServiceUnavailable,
                    "The billing provider could not create the subscription. Try again."),
                _ => new SubscribeResult(SubscribeOutcome.PendingConfirmation, plan, null),
            };
        }
        catch
        {
            // A definite refusal (422, auth, 5xx without send ambiguity): nothing was created — release the claim.
            await _store.DeleteSubscriptionClaimAsync(claim.ClaimKey, CancellationToken.None);
            throw;
        }

        await RecordSubscriptionAsync(claim, created);
        _logger.LogInformation("Subscribed {CustomerReference} to plan {PlanHandle}: Maxio customer {CustomerId}, subscription {SubscriptionId} ({State}).",
            claim.CustomerReference, plan.Handle, customerId, created.Id, created.State);
        return new SubscribeResult(SubscribeOutcome.Created, plan, created);
    }

    private Task RecordSubscriptionAsync(SubscriptionClaim claim, BillingSubscription subscription)
    {
        claim.MarkCreated(subscription.Id, subscription.State, _clock.GetUtcNow());
        return _store.UpdateSubscriptionClaimAsync(claim, CancellationToken.None);
    }

    private bool IsStale(DateTimeOffset updatedAt) => _clock.GetUtcNow() - updatedAt > StaleClaimAge;

    private static BillingException InProgress() =>
        new(StatusCodes.Status409Conflict, "A subscription request for this account is already in progress.");

    private static BillingException ConfirmationPending(string what) =>
        new(StatusCodes.Status503ServiceUnavailable,
            $"The billing provider has not confirmed {what} yet. It is being confirmed automatically; try again in a minute.");

    /// <summary>
    /// The one home of the request budget: every Maxio call made for a PublicApi request shares one
    /// deadline, linked to the caller's own cancellation.
    /// </summary>
    private async Task<T> BoundedAsync<T>(CancellationToken callerToken, Func<CancellationToken, Task<T>> work)
    {
        using var deadline = new CancellationTokenSource(RequestBudget, _clock);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline.Token);
        try
        {
            return await work(budget.Token);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            _logger.LogWarning("Billing request exceeded its {Budget} budget.", RequestBudget);
            throw new BillingException(StatusCodes.Status504GatewayTimeout, "The billing provider did not answer in time.", ex);
        }
    }
}
