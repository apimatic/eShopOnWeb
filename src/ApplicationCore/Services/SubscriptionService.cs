using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// The subscribe flow. The billing system is the source of truth for customers and subscriptions; the
/// claim store only makes sure two requests cannot make the same write.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    /// <summary>Upper bound on the billing work done for one request.</summary>
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    /// <summary>Time allowed to find out what happened to a write whose answer was lost.</summary>
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(10);

    /// <summary>How long a duplicate request waits for the one in flight before giving up.</summary>
    private static readonly TimeSpan DuplicateWait = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>After this long an unfinished claim is presumed abandoned.</summary>
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(2);

    private const string FallbackLastName = "eShopOnWeb";

    private readonly IBillingGateway _billing;
    private readonly IBillingClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _time;

    public SubscriptionService(IBillingGateway billing, IBillingClaimStore claims,
        IAppLogger<SubscriptionService> logger, TimeProvider time)
    {
        _billing = billing;
        _claims = claims;
        _logger = logger;
        _time = time;
    }

    public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        WithinBudgetAsync((reads, _) => _billing.ListPlansAsync(reads), cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken) =>
        WithinBudgetAsync<IReadOnlyList<CustomerSubscription>>(async (reads, _) =>
        {
            var customer = await _billing.FindCustomerAsync(subscriber.CustomerReference, reads);
            if (customer is null)
            {
                return Array.Empty<CustomerSubscription>();
            }

            var subscriptions = (await _billing.ListSubscriptionsAsync(customer.Id, reads)).ToList();
            await SettleUnknownClaimsAsync(subscriber.CustomerReference, subscriptions, reads);
            return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
        }, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken) =>
        WithinBudgetAsync(async (reads, writes) =>
        {
            await EnsurePlanIsOnOfferAsync(planHandle, reads);
            var customer = await EnsureCustomerAsync(subscriber, reads, writes);
            return await EnsureSubscriptionAsync(customer, planHandle, reads, writes);
        }, cancellationToken);

    /// <summary>
    /// Runs billing work under one time budget. Reads also stop when the caller goes away; writes do not,
    /// so that a closed connection cannot abandon a write half way.
    /// </summary>
    private static async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
    {
        using var writes = new CancellationTokenSource(RequestBudget);
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(writes.Token, cancellationToken);
        try
        {
            return await work(reads.Token, writes.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingError.Unavailable,
                "The billing system did not answer in time. Please try again.", ex);
        }
    }

    private async Task EnsurePlanIsOnOfferAsync(string planHandle, CancellationToken reads)
    {
        var catalog = await _billing.ListPlansAsync(reads);
        if (catalog.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
        {
            return;
        }

        if (catalog.Truncated)
        {
            throw new BillingException(BillingError.Unavailable,
                "The plan could not be confirmed because the plan list is too long to read in full.");
        }

        throw new BillingException(BillingError.UnknownPlan, $"There is no subscription plan '{planHandle}'.");
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken reads,
        CancellationToken writes)
    {
        var reference = subscriber.CustomerReference;
        var key = $"customer:{Hashed(reference)}";
        var giveUpAt = _time.GetUtcNow() + DuplicateWait;

        while (true)
        {
            var existing = await _billing.FindCustomerAsync(reference, reads);
            if (existing is not null)
            {
                return existing;
            }

            var claim = new BillingClaim(key, NewReference(), _time.GetUtcNow());
            var held = await _claims.GetAsync(key, writes);
            var claimed = held is null
                ? await _claims.TryAddAsync(claim, writes)
                : await TryTakeOverCustomerClaimAsync(claim, held, writes);
            if (claimed)
            {
                return await CreateCustomerHoldingClaimAsync(claim, subscriber, reads, writes);
            }

            if (_time.GetUtcNow() >= giveUpAt)
            {
                throw InProgress();
            }

            await Task.Delay(PollInterval, _time, reads);
        }
    }

    /// <summary>
    /// The billing system keeps customer references unique, so a create whose result is unknown can be
    /// taken over at once: at worst it is refused and the existing customer is read back.
    /// </summary>
    private async Task<bool> TryTakeOverCustomerClaimAsync(BillingClaim claim, BillingClaim held,
        CancellationToken writes) =>
        (held.State == BillingClaimState.Unknown || IsStale(held))
            && await _claims.TryUpdateAsync(claim, held.Reference, writes);

    private async Task<BillingCustomer> CreateCustomerHoldingClaimAsync(BillingClaim claim, Subscriber subscriber,
        CancellationToken reads, CancellationToken writes)
    {
        var reference = subscriber.CustomerReference;
        try
        {
            // Another request may have created the customer between our first read and the claim.
            var existing = await _billing.FindCustomerAsync(reference, reads);
            if (existing is not null)
            {
                return existing;
            }

            try
            {
                var created = await _billing.CreateCustomerAsync(ToNewCustomer(subscriber), writes);
                _logger.LogInformation("Created billing customer {CustomerId}.", created.Id);
                return created;
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var landed = await ReconcileAsync(ct => _billing.FindCustomerAsync(reference, ct));
                if (landed is not null)
                {
                    return landed;
                }

                await SaveQuietlyAsync(() =>
                {
                    claim.MarkUnknown(_time.GetUtcNow());
                    return _claims.TryUpdateAsync(claim, claim.Reference, CancellationToken.None);
                });
                throw;
            }
            catch (BillingException ex) when (ex.Error == BillingError.Rejected)
            {
                // The refusal may be "reference already taken" by a writer outside this claim.
                var taken = await _billing.FindCustomerAsync(reference, reads);
                if (taken is null)
                {
                    throw;
                }

                return taken;
            }
        }
        finally
        {
            // A claim left Unknown stays behind for the next request to resolve.
            if (claim.State != BillingClaimState.Unknown)
            {
                await SaveQuietlyAsync(() => _claims.TryRemoveAsync(claim, CancellationToken.None));
            }
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(BillingCustomer customer, string planHandle,
        CancellationToken reads, CancellationToken writes)
    {
        var key = SubscriptionKeyPrefix(customer.Reference) + planHandle;
        var giveUpAt = _time.GetUtcNow() + DuplicateWait;

        while (true)
        {
            var claim = new BillingClaim(key, NewReference(), _time.GetUtcNow());
            var held = await _claims.GetAsync(key, writes);
            if (held is null)
            {
                if (await _claims.TryAddAsync(claim, writes))
                {
                    return await CreateSubscriptionHoldingClaimAsync(claim, customer, planHandle, reads, writes);
                }

                continue; // another request claimed it first
            }

            if (held.State == BillingClaimState.Pending && !IsStale(held))
            {
                // The same subscription is being created right now: wait for that request to finish.
                if (_time.GetUtcNow() >= giveUpAt)
                {
                    throw InProgress();
                }

                await Task.Delay(PollInterval, _time, reads);
                continue;
            }

            var live = await FindLiveSubscriptionAsync(customer.Id, planHandle, reads)
                ?? await FindByReferenceIfLiveAsync(held.Reference, planHandle, reads);
            if (live is not null)
            {
                await CompleteQuietlyAsync(held, live.Id);
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, live);
            }

            // Nothing live. A recent unknown write may still land, so it is left alone for a while.
            if (held.State == BillingClaimState.Unknown && !IsStale(held))
            {
                return new SubscribeResult(SubscribeOutcome.Pending, null);
            }

            // The subscription has ended, or the earlier attempt never landed: start again.
            if (await _claims.TryUpdateAsync(claim, held.Reference, writes))
            {
                return await CreateSubscriptionHoldingClaimAsync(claim, customer, planHandle, reads, writes);
            }
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionHoldingClaimAsync(BillingClaim claim,
        BillingCustomer customer, string planHandle, CancellationToken reads, CancellationToken writes)
    {
        CustomerSubscription created;
        try
        {
            // The claim is local and may be new after a restart, so ask the billing system before writing.
            var live = await FindLiveSubscriptionAsync(customer.Id, planHandle, reads);
            if (live is not null)
            {
                await CompleteQuietlyAsync(claim, live.Id);
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, live);
            }
        }
        catch
        {
            await SaveQuietlyAsync(() => _claims.TryRemoveAsync(claim, CancellationToken.None));
            throw;
        }

        try
        {
            created = await _billing.CreateSubscriptionAsync(customer.Id, planHandle, claim.Reference, writes);
        }
        catch (BillingException ex) when (!ex.OutcomeUnknown)
        {
            await SaveQuietlyAsync(() => _claims.TryRemoveAsync(claim, CancellationToken.None));
            throw;
        }
        catch (Exception ex)
        {
            // The write may have taken effect: look for it before saying anything.
            _logger.LogWarning("Outcome of creating subscription {Reference} is unknown: {Reason}",
                claim.Reference, ex.Message);

            var landed = await ReconcileAsync(ct => _billing.FindSubscriptionAsync(claim.Reference, ct));
            if (landed is not null)
            {
                await CompleteQuietlyAsync(claim, landed.Id);
                return new SubscribeResult(SubscribeOutcome.Created, landed);
            }

            await SaveQuietlyAsync(() =>
            {
                claim.MarkUnknown(_time.GetUtcNow());
                return _claims.TryUpdateAsync(claim, claim.Reference, CancellationToken.None);
            });
            return new SubscribeResult(SubscribeOutcome.Pending, null);
        }

        await CompleteQuietlyAsync(claim, created.Id);
        _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for customer {CustomerId}.",
            created.Id, planHandle, customer.Id);
        return new SubscribeResult(SubscribeOutcome.Created, created);
    }

    /// <summary>Resolves this shopper's earlier writes whose results were never confirmed.</summary>
    private async Task SettleUnknownClaimsAsync(string customerReference, List<CustomerSubscription> subscriptions,
        CancellationToken reads)
    {
        try
        {
            var claims = await _claims.ListByKeyPrefixAsync(SubscriptionKeyPrefix(customerReference), reads);
            foreach (var claim in claims.Where(c => c.State == BillingClaimState.Unknown))
            {
                var landed = subscriptions.FirstOrDefault(s => s.Reference == claim.Reference);
                if (landed is null)
                {
                    landed = await _billing.FindSubscriptionAsync(claim.Reference, reads);
                    if (landed is not null)
                    {
                        subscriptions.Add(landed);
                    }
                }

                if (landed is not null)
                {
                    await CompleteQuietlyAsync(claim, landed.Id);
                }
                else if (IsStale(claim))
                {
                    await SaveQuietlyAsync(() => _claims.TryRemoveAsync(claim, CancellationToken.None));
                }
            }
        }
        catch (BillingException ex)
        {
            // The list the shopper asked for was read; settling can wait for the next request.
            _logger.LogWarning("Could not settle unconfirmed subscriptions: {Reason}", ex.Message);
        }
    }

    private async Task<CustomerSubscription?> FindLiveSubscriptionAsync(int customerId, string planHandle,
        CancellationToken reads)
    {
        var subscriptions = await _billing.ListSubscriptionsAsync(customerId, reads);
        return subscriptions.FirstOrDefault(s => IsLiveOnPlan(s, planHandle));
    }

    private async Task<CustomerSubscription?> FindByReferenceIfLiveAsync(string reference, string planHandle,
        CancellationToken reads)
    {
        var found = await _billing.FindSubscriptionAsync(reference, reads);
        return found is not null && IsLiveOnPlan(found, planHandle) ? found : null;
    }

    private static bool IsLiveOnPlan(CustomerSubscription subscription, string planHandle) =>
        !subscription.HasEnded && string.Equals(subscription.PlanHandle, planHandle, StringComparison.Ordinal);

    private async Task<T?> ReconcileAsync<T>(Func<CancellationToken, Task<T?>> read) where T : class
    {
        using var budget = new CancellationTokenSource(ReconcileBudget);
        try
        {
            return await read(budget.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning("Could not confirm the result of a billing write: {Reason}", ex.Message);
            return null;
        }
    }

    private Task CompleteQuietlyAsync(BillingClaim claim, int subscriptionId) =>
        SaveQuietlyAsync(() =>
        {
            claim.Complete(subscriptionId, _time.GetUtcNow());
            return _claims.TryUpdateAsync(claim, claim.Reference, CancellationToken.None);
        });

    /// <summary>
    /// Bookkeeping after the billing system has answered must not turn that answer into an error. A claim
    /// left behind is resolved against the billing system by a later request.
    /// </summary>
    private async Task SaveQuietlyAsync(Func<Task> save)
    {
        try
        {
            await save();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not update a billing claim: {Reason}", ex.Message);
        }
    }

    private bool IsStale(BillingClaim claim) => _time.GetUtcNow() - claim.UpdatedAt > StaleClaimAge;

    private static string SubscriptionKeyPrefix(string customerReference) =>
        $"subscription:{Hashed(customerReference)}:";

    /// <summary>Claim keys end up in database error logs, so they must not carry email addresses.</summary>
    private static string Hashed(string customerReference) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(customerReference)));

    private static string NewReference() => $"eshop-{Guid.NewGuid():N}";

    private static BillingException InProgress() => new(BillingError.InProgress,
        "An identical subscription request is still being processed. Check your subscriptions shortly.");

    private static NewBillingCustomer ToNewCustomer(Subscriber subscriber)
    {
        // eShopOnWeb does not collect names, so one is made from the address.
        var firstName = subscriber.Email.Split('@')[0];
        return new NewBillingCustomer(subscriber.CustomerReference, subscriber.Email,
            string.IsNullOrWhiteSpace(firstName) ? subscriber.CustomerReference : firstName,
            FallbackLastName);
    }
}
