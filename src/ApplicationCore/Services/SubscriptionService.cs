using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    // Everything one request reads (and any waiting it does) shares this budget. Writes bound themselves.
    private static readonly TimeSpan _readBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _settleBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _claimPollInterval = TimeSpan.FromMilliseconds(250);
    private const int SettleBatchSize = 50;

    private readonly IBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly IShopperDirectory _shoppers;
    private readonly TimeProvider _clock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway gateway,
        IBillingClaimStore claims,
        IShopperDirectory shoppers,
        TimeProvider clock,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _shoppers = shoppers;
        _clock = clock;
        _logger = logger;
    }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        WithinReadBudgetAsync(_gateway.ListPlansAsync, cancellationToken);

    public Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        return WithinReadBudgetAsync<IReadOnlyList<ShopperSubscription>>(async token =>
        {
            var customer = await _gateway.FindCustomerAsync(BillingReferences.ForCustomer(userName), token);
            if (customer is null)
            {
                return Array.Empty<ShopperSubscription>();
            }

            var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, token);
            return subscriptions.OrderByDescending(s => s.Id).ToList();
        }, cancellationToken);
    }

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        return WithinReadBudgetAsync(async token =>
        {
            var plan = await GetOfferedPlanAsync(planHandle, token);
            var customer = await EnsureCustomerAsync(userName, token);
            var result = await EnsureSubscriptionAsync(customer, plan, token);

            _logger.LogInformation(
                "Subscribe finished for customer {CustomerReference}: plan {PlanHandle}, subscription {SubscriptionId}, created {Created}.",
                customer.Reference, plan.Handle, result.Subscription.Id, result.Created);
            return result;
        }, cancellationToken);
    }

    public async Task SettleClaimsAsync(CancellationToken cancellationToken)
    {
        foreach (var claim in await _claims.ListUnsettledAsync(SettleBatchSize, cancellationToken))
        {
            try
            {
                IBillingRecord? record = claim.Kind == BillingClaimKind.Customer
                    ? await _gateway.FindCustomerAsync(claim.Reference, cancellationToken)
                    : await _gateway.FindSubscriptionAsync(claim.Reference, cancellationToken);

                if (record is not null)
                {
                    await _claims.CompleteAsync(claim, record.Id);
                    _logger.LogInformation("Settled billing claim {Reference}: the provider holds it as {ProviderId}.",
                        claim.Reference, record.Id);
                }
                else if (claim.IsLeaseExpired(_clock.GetUtcNow()))
                {
                    await _claims.ReleaseAsync(claim);
                    _logger.LogInformation("Settled billing claim {Reference}: the provider never received it.", claim.Reference);
                }
            }
            catch (BillingException ex)
            {
                _logger.LogWarning("Billing claim {Reference} could not be settled yet: {Failure}.", claim.Reference, ex.Failure);
            }
        }
    }

    private async Task<SubscriptionPlan> GetOfferedPlanAsync(string planHandle, CancellationToken token)
    {
        var catalog = await _gateway.ListPlansAsync(token);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal));

        if (plan is null)
        {
            throw catalog.IsComplete
                ? new BillingException(BillingFailure.PlanNotFound, "The requested subscription plan does not exist.")
                : new BillingException(BillingFailure.Unavailable, "The requested subscription plan could not be verified. Please try again later.");
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingFailure.Rejected,
                "This plan requires a payment method, which cannot be provided here.");
        }

        return plan;
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(string userName, CancellationToken token)
    {
        var reference = BillingReferences.ForCustomer(userName);

        var (customer, _) = await EnsureOnceAsync(
            BillingClaimKind.Customer,
            look: async t => (await _gateway.FindCustomerAsync(reference, t), reference),
            prepareWrite: async () =>
            {
                var newCustomer = await DescribeCustomerAsync(userName, reference);
                return () => _gateway.CreateCustomerAsync(newCustomer);
            },
            find: _gateway.FindCustomerAsync,
            token);

        return customer;
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan, CancellationToken token)
    {
        var reference = string.Empty;

        var (subscription, created) = await EnsureOnceAsync(
            BillingClaimKind.Subscription,
            look: async t =>
            {
                var all = await _gateway.ListSubscriptionsAsync(customer.Id, t);
                reference = NextReference(customer, plan, all);
                return (all.FirstOrDefault(IsCurrentlyOnPlan), reference);
            },
            prepareWrite: () => Task.FromResult<Func<Task<ShopperSubscription>>>(
                () => _gateway.CreateSubscriptionAsync(customer.Id, plan.Handle, reference)),
            find: async (sent, t) => await _gateway.FindSubscriptionAsync(sent, t) is { } found && IsCurrentlyOnPlan(found)
                ? found
                : null,
            token);

        return new SubscribeResult(subscription, created);

        bool IsCurrentlyOnPlan(ShopperSubscription s) =>
            s.IsCurrent && string.Equals(s.PlanHandle, plan.Handle, StringComparison.Ordinal);
    }

    // The first reference the customer has not used. It depends only on what the provider holds, so concurrent
    // requests arrive at the same one, while subscribing again after a cancellation gets a new one.
    private static string NextReference(BillingCustomer customer, SubscriptionPlan plan, IReadOnlyList<ShopperSubscription> all)
    {
        var used = all.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var ordinal = 1; ; ordinal++)
        {
            var reference = BillingReferences.ForSubscription(customer.Reference, plan.Handle, ordinal);
            if (!used.Contains(reference))
            {
                return reference;
            }
        }
    }

    /// <summary>
    /// Returns the record the provider already holds, or creates it exactly once however many callers ask:
    /// look at the provider, claim the write, write, record. A caller who is refused the claim waits for the
    /// holder and then looks again.
    /// </summary>
    private async Task<(T Record, bool Created)> EnsureOnceAsync<T>(
        BillingClaimKind kind,
        Func<CancellationToken, Task<(T? Existing, string Reference)>> look,
        Func<Task<Func<Task<T>>>> prepareWrite,
        Func<string, CancellationToken, Task<T?>> find,
        CancellationToken token) where T : class, IBillingRecord
    {
        while (true)
        {
            var (existing, reference) = await look(token);
            if (existing is not null)
            {
                return (existing, false);
            }

            // Anything that can fail before the write belongs here, so that it cannot strand a claim.
            var write = await prepareWrite();
            token.ThrowIfCancellationRequested();

            var claim = await _claims.TryAcquireAsync(reference, kind);
            if (claim is not null)
            {
                return await WriteUnderClaimAsync(claim, write, find);
            }

            await WaitForHolderAsync(reference, token);
        }
    }

    // No caller token from here on: once the write is sent it has to be followed through to a recorded outcome.
    private async Task<(T Record, bool Created)> WriteUnderClaimAsync<T>(
        BillingClaim claim,
        Func<Task<T>> write,
        Func<string, CancellationToken, Task<T?>> find) where T : class, IBillingRecord
    {
        T record;
        var created = true;
        try
        {
            record = await write();
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.OutcomeUnknown)
        {
            // The write may have landed. Ask the provider before telling anyone it failed.
            var landed = await TryFindAsync(claim.Reference, find);
            if (landed is null)
            {
                _logger.LogWarning("The outcome of billing write {Reference} is unknown; it will be settled later.", claim.Reference);
                await RecordAsync(claim, () => _claims.MarkUnknownAsync(claim));
                throw;
            }
            record = landed;
        }
        catch (BillingException ex)
        {
            // Refused. The reference may be refused because the record already exists: then that record is the answer.
            var existing = ex.Failure is BillingFailure.Rejected ? await TryFindAsync(claim.Reference, find) : null;
            if (existing is null)
            {
                await RecordAsync(claim, () => _claims.ReleaseAsync(claim));
                throw;
            }
            record = existing;
            created = false;
        }
        catch (Exception)
        {
            await RecordAsync(claim, () => _claims.MarkUnknownAsync(claim));
            throw;
        }

        await RecordAsync(claim, () => _claims.CompleteAsync(claim, record.Id));
        return (record, created);
    }

    private async Task<T?> TryFindAsync<T>(string reference, Func<string, CancellationToken, Task<T?>> find) where T : class
    {
        using var timeout = new CancellationTokenSource(_settleBudget, _clock);
        try
        {
            return await find(reference, timeout.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning("Re-reading billing write {Reference} failed: {Reason}.", reference, ex.GetType().Name);
            return null;
        }
    }

    // The provider has already answered, so a local failure must not change what the caller is told. The claim's
    // lease runs out and the provider look-up recovers the state.
    private async Task RecordAsync(BillingClaim claim, Func<Task> transition)
    {
        try
        {
            await transition();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Billing claim {Reference} could not be updated: {Reason}.", claim.Reference, ex.GetType().Name);
        }
    }

    private async Task WaitForHolderAsync(string reference, CancellationToken token)
    {
        try
        {
            do
            {
                await Task.Delay(_claimPollInterval, _clock, token);
                var state = await _claims.GetStateAsync(reference, token);
                if (state is BillingClaimState.Unknown)
                {
                    throw InProgress();
                }
                if (state is not BillingClaimState.Pending)
                {
                    return;
                }
            } while (true);
        }
        catch (OperationCanceledException)
        {
            throw InProgress();
        }

        static BillingException InProgress() => new(BillingFailure.InProgress,
            "Your subscription request is still being processed. Please check your subscriptions in a moment.");
    }

    private async Task<NewBillingCustomer> DescribeCustomerAsync(string userName, string reference)
    {
        var email = await _shoppers.FindEmailAsync(userName)
            ?? throw new BillingException(BillingFailure.Rejected, "An email address is required to subscribe.");

        // The shop stores no personal names but the provider requires them, so use the readable part of the login.
        var words = userName.Split('@')[0]
            .Split(new[] { '.', '_', '-', '+', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(w))
            .ToList();
        var firstName = words.FirstOrDefault() ?? "eShop";
        var lastName = words.Count > 1 ? string.Join(' ', words.Skip(1)) : "Customer";

        return new NewBillingCustomer(reference, firstName, lastName, email);
    }

    private async Task<T> WithinReadBudgetAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(_readBudget, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await work(linked.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable,
                "The billing service did not answer in time. Please try again later.", ex);
        }
    }
}
