using System;
using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    /// <summary>Bounds all provider reads made for one request, retries included.</summary>
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(25);
    /// <summary>Bounds the lookup that follows a write with an unclear outcome.</summary>
    private static readonly TimeSpan SettleReadBudget = TimeSpan.FromSeconds(8);
    /// <summary>How long a request waits for another request that is making the same write.</summary>
    private static readonly TimeSpan WaitForOtherCaller = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    /// <summary>
    /// How long after a claim was last touched a "no such record" answer is taken as final. It has to exceed the
    /// longest time a write can still be on its way to the provider.
    /// </summary>
    public static readonly TimeSpan SettlingWindow = TimeSpan.FromMinutes(2);
    private const int SettleBatchSize = 50;
    private const int MaxClaimAttempts = 3;
    private const string CustomerLastName = "eShopOnWeb";

    private readonly IBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly IShopperEmailLookup _emails;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _time;

    public SubscriptionService(IBillingGateway gateway,
        IBillingClaimStore claims,
        IShopperEmailLookup emails,
        IAppLogger<SubscriptionService> logger,
        TimeProvider time)
    {
        _gateway = gateway;
        _claims = claims;
        _emails = emails;
        _logger = logger;
        _time = time;
    }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default) =>
        WithinBudgetAsync(_gateway.ListPlansAsync, cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var customerReference = CustomerReference(userName);

        return WithinBudgetAsync(async ct =>
        {
            var customer = await _gateway.FindCustomerAsync(customerReference, ct);
            return customer is null ? [] : await _gateway.ListSubscriptionsAsync(customer.Id, ct);
        }, cancellationToken);
    }

    public Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken = default)
    {
        var customerReference = CustomerReference(userName);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailure.InvalidRequest, "planHandle is required.");
        }

        return WithinBudgetAsync(async ct =>
        {
            var plan = await GetSubscribablePlanAsync(planHandle.Trim(), ct);

            var customer = await EnsureCustomerAsync(userName, customerReference, ct);
            if (customer is null)
            {
                return new SubscribeResult(SubscribeStatus.Pending, plan, null);
            }

            var toThisPlan = (await _gateway.ListSubscriptionsAsync(customer.Id, ct)).Where(s => IsForPlan(s, plan)).ToList();

            // Subscribing again after a subscription ended is a new purchase, so it needs a new reference. Deriving
            // it from the last ended subscription makes concurrent requests agree on that reference.
            var lastEndedId = toThisPlan.Where(s => s.HasEnded).Select(s => s.Id).DefaultIfEmpty(0).Max();
            var reference = SubscriptionReference(userName, plan.Handle, lastEndedId);

            var current = toThisPlan.Where(s => !s.HasEnded).MaxBy(s => s.Id);
            if (current is not null)
            {
                if (await WaitForOwnerAsync(BillingClaim.KeyFor(BillingClaimKind.Subscription, reference), ct))
                {
                    // It was listed while another request was still creating it, so it may lack its billing dates.
                    current = await _gateway.FindSubscriptionAsync(reference, ct) ?? current;
                }
                return new SubscribeResult(SubscribeStatus.Existing, plan, current);
            }

            var (subscription, created) = await WriteOnceAsync(BillingClaimKind.Subscription, reference,
                find: token => _gateway.FindSubscriptionAsync(reference, token),
                create: token => _gateway.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, token),
                idOf: s => s.Id,
                ct);

            var status = subscription is null ? SubscribeStatus.Pending
                : created ? SubscribeStatus.Created
                : SubscribeStatus.Existing;
            return new SubscribeResult(status, plan, subscription);
        }, cancellationToken);
    }

    public async Task SettleOpenClaimsAsync(CancellationToken cancellationToken = default)
    {
        var open = await _claims.ListUnsettledAsync(_time.GetUtcNow() - SettlingWindow, SettleBatchSize, cancellationToken);
        foreach (var claim in open)
        {
            try
            {
                var providerId = claim.Kind == BillingClaimKind.Customer
                    ? (await _gateway.FindCustomerAsync(claim.Reference, cancellationToken))?.Id
                    : (await _gateway.FindSubscriptionAsync(claim.Reference, cancellationToken))?.Id;

                if (providerId is not null)
                {
                    await _claims.TryUpdateAsync(claim, c => c.Complete(providerId.Value, _time.GetUtcNow()), cancellationToken);
                    _logger.LogInformation("Billing write settled as completed: {Kind} {ProviderId}.", claim.Kind, providerId);
                }
                else
                {
                    await _claims.TryReleaseAsync(claim, cancellationToken);
                    _logger.LogInformation("Billing write settled as never made: {Kind} claimed at {CreatedAt}.", claim.Kind, claim.CreatedAt);
                }
            }
            catch (BillingException ex)
            {
                // Still unknown. The claim stays in place and the next run looks again.
                _logger.LogWarning("Could not settle a {Kind} billing write claimed at {CreatedAt}: {Message}", claim.Kind, claim.CreatedAt, ex.Message);
            }
        }
    }

    private async Task<SubscriptionPlan> GetSubscribablePlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var catalog = await _gateway.ListPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));

        if (plan is null && catalog.IsTruncated)
        {
            throw new BillingException(BillingFailure.ProviderError, "The plan could not be verified because the plan catalog is incomplete.");
        }
        if (plan is null)
        {
            throw new BillingException(BillingFailure.InvalidRequest, "planHandle does not match an available subscription plan.");
        }
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingFailure.Rejected, "This plan requires a payment method, which cannot be provided here.");
        }
        return plan;
    }

    /// <returns>Null when the outcome of creating the customer is still open.</returns>
    private async Task<BillingCustomer?> EnsureCustomerAsync(string userName, string reference, CancellationToken cancellationToken)
    {
        var existing = await _gateway.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var email = await _emails.FindEmailAsync(userName) ?? userName.Trim();
        var at = email.IndexOf('@');
        if (at < 1)
        {
            throw new BillingException(BillingFailure.Rejected, "Your account needs an email address before you can subscribe.");
        }

        // Accounts hold no names, but the provider requires both.
        var newCustomer = new NewBillingCustomer(reference, email, FirstName: email[..at], CustomerLastName);
        var (customer, _) = await WriteOnceAsync(BillingClaimKind.Customer, reference,
            find: token => _gateway.FindCustomerAsync(reference, token),
            create: token => _gateway.CreateCustomerAsync(newCustomer, token),
            idOf: c => c.Id,
            cancellationToken);
        return customer;
    }

    /// <summary>Makes a provider write at most once across concurrent and repeated requests: claim, write, record.</summary>
    /// <returns>The record, and whether this call created it. A null record means the outcome is still open.</returns>
    private async Task<(T? Record, bool Created)> WriteOnceAsync<T>(BillingClaimKind kind, string reference,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create,
        Func<T, int> idOf,
        CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            var claim = new BillingClaim(kind, reference, _time.GetUtcNow());
            if (await _claims.TryClaimAsync(claim, cancellationToken))
            {
                return await WriteClaimedAsync(claim, find, create, idOf);
            }

            // Another request holds the claim, now or from earlier. Its write is the one that counts.
            await WaitForOwnerAsync(claim.Key, cancellationToken);
            var existing = await _claims.FindAsync(claim.Key, cancellationToken);
            if (await find(cancellationToken) is { } record)
            {
                return (record, false);
            }

            // With the claim gone, or still without a record long after the write, that write never happened or its
            // record was removed. Releasing works for one caller only, and all of them then compete for a new claim.
            var canTryAgain = existing is null || !IsRecent(existing);
            if (!canTryAgain || attempt == MaxClaimAttempts)
            {
                return (null, false);
            }
            if (existing is not null)
            {
                await _claims.TryReleaseAsync(existing, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Waits, for a limited time, while another request is making the write behind a claim. Until it is done the
    /// provider may show the record half finished.
    /// </summary>
    /// <returns>True when there was something to wait for.</returns>
    private async Task<bool> WaitForOwnerAsync(string key, CancellationToken cancellationToken)
    {
        var waitUntil = _time.GetUtcNow() + WaitForOtherCaller;
        var waited = false;

        while (await _claims.FindAsync(key, cancellationToken) is { State: BillingClaimState.InProgress } claim
            && IsRecent(claim)
            && _time.GetUtcNow() < waitUntil)
        {
            waited = true;
            await Task.Delay(PollInterval, _time, cancellationToken);
        }
        return waited;
    }

    private bool IsRecent(BillingClaim claim) => _time.GetUtcNow() <= claim.UpdatedAt + SettlingWindow;

    /// <remarks>
    /// Takes no caller token on purpose: a shopper who closes the page must not abort a write halfway and leave
    /// its outcome open. The gateway bounds the write itself.
    /// </remarks>
    private async Task<(T? Record, bool Created)> WriteClaimedAsync<T>(BillingClaim claim,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create,
        Func<T, int> idOf) where T : class
    {
        T? record;
        try
        {
            record = await create(CancellationToken.None);
        }
        catch (BillingException ex)
        {
            // The write may have landed after all, or been refused because an earlier attempt already did.
            record = ex.OutcomeUnknown || ex.Failure == BillingFailure.Rejected ? await TryFindAsync(find) : null;

            if (record is null && ex.OutcomeUnknown)
            {
                _logger.LogWarning("The outcome of a {Kind} billing write is unknown; it will be settled in the background.", claim.Kind);
                await RecordAsync(claim, c => c.MarkUnknown(_time.GetUtcNow()));
                return (null, false);
            }
            if (record is null)
            {
                await _claims.TryReleaseAsync(claim, CancellationToken.None);
                throw;
            }
        }

        await RecordAsync(claim, c => c.Complete(idOf(record), _time.GetUtcNow()));
        _logger.LogInformation("Billing {Kind} {ProviderId} created.", claim.Kind, idOf(record));
        return (record, true);
    }

    private async Task<T?> TryFindAsync<T>(Func<CancellationToken, Task<T?>> find) where T : class
    {
        using var timeout = new CancellationTokenSource(SettleReadBudget, _time);
        try
        {
            return await find(timeout.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The provider's answer stands even if it cannot be recorded: the claim then stays in progress, which keeps
    /// blocking duplicates until <see cref="SettleOpenClaimsAsync"/> completes it.
    /// </summary>
    private async Task RecordAsync(BillingClaim claim, Action<BillingClaim> change)
    {
        try
        {
            await _claims.TryUpdateAsync(claim, change, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not record the outcome of a {Kind} billing write: {Error}", claim.Kind, ex);
        }
    }

    private async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(ReadBudget, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await action(linked.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.ProviderUnavailable, "The billing service did not respond in time. Please try again.", ex);
        }
    }

    private static bool IsForPlan(CustomerSubscription subscription, SubscriptionPlan plan) =>
        (plan.Id is not null && subscription.PlanId == plan.Id)
        || string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.Ordinal);

    // Identity matches user names case-insensitively and the token repeats whatever casing was typed at login, so the
    // name is normalized before anything is derived from it.
    private static string Normalize(string userName)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        return userName.Trim().ToLowerInvariant();
    }

    private static string CustomerReference(string userName) => $"eshopweb:{Normalize(userName)}";

    private static string SubscriptionReference(string userName, string planHandle, int lastEndedId)
    {
        var userHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(userName))))[..32].ToLowerInvariant();
        return $"eshopweb:{userHash}:{planHandle}:{lastEndedId}";
    }
}
