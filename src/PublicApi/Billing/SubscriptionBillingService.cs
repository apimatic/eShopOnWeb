using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The subscribe flow. The billing provider is the record of customers and subscriptions; the only local
/// state is the claim that stops concurrent or repeated requests from writing twice.
/// </summary>
public class SubscriptionBillingService : ISubscriptionBillingService
{
    private const string ReferencePrefix = "eshop:";

    private readonly MaxioBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SubscriptionBillingTimings _timings;
    private readonly TimeProvider _clock;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(MaxioBillingGateway gateway, IBillingClaimStore claims,
        UserManager<ApplicationUser> userManager, SubscriptionBillingTimings timings, TimeProvider clock,
        ILogger<SubscriptionBillingService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _userManager = userManager;
        _timings = timings;
        _clock = clock;
        _logger = logger;
    }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken requestAborted)
        => WithinBudgetAsync(requestAborted, (reads, _) => _gateway.ListPlansAsync(reads));

    public async Task<SubscribeResult> SubscribeAsync(string userName, string? productHandle,
        CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new BillingException(StatusCodes.Status400BadRequest, "productHandle is required.");
        }

        var customer = await GetBillingCustomerAsync(userName);

        return await WithinBudgetAsync(requestAborted, async (reads, budget) =>
        {
            var plan = await GetOfferedPlanAsync(productHandle.Trim(), reads);
            var customerId = await EnsureCustomerAsync(customer, reads, budget);
            var result = await SubscribeCustomerAsync(customer, customerId, plan, budget);

            _logger.LogInformation("Subscription {SubscriptionId} to {ProductHandle} for {UserName}: {Outcome}.",
                result.Subscription.Id, plan.ProductHandle, userName, result.Created ? "created" : "already existed");

            return result;
        });
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName,
        CancellationToken requestAborted)
    {
        var customer = await GetBillingCustomerAsync(userName);

        return await WithinBudgetAsync<IReadOnlyList<SubscriptionDto>>(requestAborted, async (reads, _) =>
        {
            var customerId = await _gateway.FindCustomerIdAsync(customer.Reference, reads);
            if (customerId is null)
            {
                return Array.Empty<SubscriptionDto>();
            }

            var subscriptions = await _gateway.ListSubscriptionsAsync(customerId.Value, reads);
            await SettleUnknownClaimsAsync(customer, subscriptions, reads);

            return subscriptions.OrderByDescending(subscription => subscription.CreatedAt).ToList();
        });
    }

    /// <summary>
    /// Runs provider calls under one ceiling. The first token also ends when the caller disconnects and is for
    /// work before any write; the second ignores the disconnect, so a write is never abandoned half way.
    /// </summary>
    private async Task<T> WithinBudgetAsync<T>(CancellationToken requestAborted,
        Func<CancellationToken, CancellationToken, Task<T>> work)
    {
        using var budget = new CancellationTokenSource(_timings.RequestBudget, _clock);
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, requestAborted);

        try
        {
            return await work(reads.Token, budget.Token);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested)
        {
            throw new BillingException(StatusCodes.Status504GatewayTimeout,
                "The billing provider did not answer in time.", ex);
        }
    }

    private async Task<BillingCustomer> GetBillingCustomerAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
        {
            throw new BillingException(StatusCodes.Status401Unauthorized, "The signed-in user no longer exists.");
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;

        // Keyed on the user name, not the Identity id: ids are regenerated when the database is re-seeded,
        // which would create a second billing customer for the same person. eShopOnWeb stores no personal
        // names, so they are derived.
        return new BillingCustomer(
            Reference: ReferencePrefix + user.UserName.ToLowerInvariant(),
            Email: email,
            FirstName: email.Split('@')[0],
            LastName: "eShopOnWeb");
    }

    /// <summary>A caller may only subscribe to a plan this application lists.</summary>
    private async Task<SubscriptionPlanDto> GetOfferedPlanAsync(string productHandle, CancellationToken cancellationToken)
    {
        var catalog = await _gateway.ListPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p =>
            string.Equals(p.ProductHandle, productHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is not null)
        {
            return plan;
        }

        throw catalog.IsTruncated
            ? new BillingException(StatusCodes.Status502BadGateway, "The plan list is too long to check this plan.")
            : new BillingException(StatusCodes.Status400BadRequest, $"Unknown subscription plan '{productHandle}'.");
    }

    private async Task<int> EnsureCustomerAsync(BillingCustomer customer, CancellationToken reads,
        CancellationToken budget)
    {
        var customerId = await _gateway.FindCustomerIdAsync(customer.Reference, reads);
        if (customerId is not null)
        {
            return customerId.Value;
        }

        var key = $"customer:{customer.Reference}";
        // An abandoned customer claim can simply be dropped: the provider allows one customer per reference.
        var claim = await AcquireClaimAsync(key, NewToken(),
            existing => _claims.ReleaseAsync(key, existing.Token, budget), budget);
        try
        {
            // Another request may have created the customer between the first look and the claim.
            customerId = await _gateway.FindCustomerIdAsync(customer.Reference, budget);
            if (customerId is not null)
            {
                return customerId.Value;
            }

            try
            {
                return await _gateway.CreateCustomerAsync(customer, budget);
            }
            catch (Exception ex) when (ex is BillingException or OperationCanceledException)
            {
                // Either the reference is already taken or the answer was lost: look it up.
                customerId = await ReconcileAsync(token => _gateway.FindCustomerIdAsync(customer.Reference, token));
                if (customerId is not null)
                {
                    return customerId.Value;
                }

                if (ex is BillingException { OutcomeUnknown: false })
                {
                    throw;
                }

                throw new BillingException(StatusCodes.Status503ServiceUnavailable,
                    "Your billing account could not be confirmed. No subscription was created; try again.", ex);
            }
        }
        finally
        {
            await _claims.ReleaseAsync(key, claim.Token, CancellationToken.None);
        }
    }

    private async Task<SubscribeResult> SubscribeCustomerAsync(BillingCustomer customer, int customerId,
        SubscriptionPlanDto plan, CancellationToken budget)
    {
        var key = SubscriptionClaimKey(customer, plan.ProductHandle);
        var claim = await AcquireClaimAsync(key, "eshop-" + NewToken(),
            existing => SettleAbandonedSubscriptionAsync(existing, budget), budget);

        var outcomeKnown = true;
        try
        {
            var existing = await FindLiveSubscriptionAsync(customerId, plan.ProductHandle, budget);
            if (existing is not null)
            {
                return new SubscribeResult(existing, Created: false);
            }

            try
            {
                var created = await _gateway.CreateSubscriptionAsync(customerId, plan.ProductHandle, claim.Token, budget);
                return new SubscribeResult(created, Created: true);
            }
            catch (Exception ex) when (ex is OperationCanceledException or BillingException { OutcomeUnknown: true })
            {
                var found = await ReconcileAsync(async token =>
                    await _gateway.FindSubscriptionAsync(claim.Token, token)
                    ?? await FindLiveSubscriptionAsync(customerId, plan.ProductHandle, token));
                if (found is not null)
                {
                    return new SubscribeResult(found, Created: true);
                }

                outcomeKnown = false;
                await _claims.MarkOutcomeUnknownAsync(key, claim.Token, CancellationToken.None);
                _logger.LogError(ex, "Outcome of subscribing {Reference} is unknown (subscription reference {SubscriptionReference}).",
                    customer.Reference, claim.Token);

                throw OutcomeStillUnknown(ex);
            }
        }
        finally
        {
            if (outcomeKnown)
            {
                await _claims.ReleaseAsync(key, claim.Token, CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Takes the exclusive claim on a write. While another request holds it, waits for that request to finish
    /// so that a double submit ends with both callers seeing the same result.
    /// </summary>
    private async Task<BillingClaim> AcquireClaimAsync(string key, string token,
        Func<BillingClaim, Task> settleAbandoned, CancellationToken cancellationToken)
    {
        var giveUpAt = _clock.GetUtcNow() + _timings.PendingClaimWait;

        while (true)
        {
            // Look before inserting so that waiting does not log a refused insert on every poll. The insert
            // is still what decides who gets the claim.
            var existing = await _claims.FindAsync(key, cancellationToken);
            if (existing is null)
            {
                var claim = new BillingClaim(key, token, _clock.GetUtcNow());
                if (await _claims.TryAddAsync(claim, cancellationToken))
                {
                    return claim;
                }
            }
            else if (existing.Status == BillingClaimStatus.Unknown || IsExpired(existing))
            {
                await settleAbandoned(existing);
                continue;
            }

            if (_clock.GetUtcNow() >= giveUpAt)
            {
                throw new BillingException(StatusCodes.Status409Conflict,
                    "A subscription request is already in progress. Check My Subscriptions shortly.");
            }

            await Task.Delay(_timings.PendingClaimPollInterval, _clock, cancellationToken);
        }
    }

    /// <summary>
    /// An earlier attempt never reported its outcome. Look for its subscription; until it shows up or the claim
    /// expires, nothing new is created.
    /// </summary>
    private async Task SettleAbandonedSubscriptionAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        var found = await _gateway.FindSubscriptionAsync(claim.Token, cancellationToken);
        if (found is null && !IsExpired(claim))
        {
            throw OutcomeStillUnknown(null);
        }

        await _claims.ReleaseAsync(claim.Key, claim.Token, cancellationToken);
    }

    private async Task SettleUnknownClaimsAsync(BillingCustomer customer, IEnumerable<SubscriptionDto> subscriptions,
        CancellationToken cancellationToken)
    {
        foreach (var subscription in subscriptions)
        {
            if (subscription.ProductHandle is null || SubscriptionStates.IsEnded(subscription.State))
            {
                continue;
            }

            var claim = await _claims.FindAsync(SubscriptionClaimKey(customer, subscription.ProductHandle), cancellationToken);
            if (claim?.Status == BillingClaimStatus.Unknown)
            {
                await _claims.ReleaseAsync(claim.Key, claim.Token, cancellationToken);
            }
        }
    }

    private async Task<SubscriptionDto?> FindLiveSubscriptionAsync(int customerId, string productHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _gateway.ListSubscriptionsAsync(customerId, cancellationToken);

        return subscriptions.FirstOrDefault(s =>
            string.Equals(s.ProductHandle, productHandle, StringComparison.OrdinalIgnoreCase)
            && !SubscriptionStates.IsEnded(s.State));
    }

    /// <summary>Re-reads the provider after a failed write, on fresh time. Null means "could not confirm".</summary>
    private async Task<T?> ReconcileAsync<T>(Func<CancellationToken, Task<T?>> read)
    {
        using var timeout = new CancellationTokenSource(_timings.ReconcileBudget, _clock);
        try
        {
            return await read(timeout.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not re-read the billing provider after a failed write.");
            return default;
        }
    }

    private bool IsExpired(BillingClaim claim) => _clock.GetUtcNow() - claim.CreatedAt >= _timings.ClaimExpiry;

    private static BillingException OutcomeStillUnknown(Exception? cause)
        => new(StatusCodes.Status503ServiceUnavailable,
            "Your subscription request was sent but its outcome is not yet known. Check My Subscriptions before trying again.",
            cause, outcomeUnknown: true);

    private static string SubscriptionClaimKey(BillingCustomer customer, string productHandle)
        => $"subscription:{customer.Reference}:{productHandle.ToLowerInvariant()}";

    private static string NewToken() => Guid.NewGuid().ToString("N");
}
