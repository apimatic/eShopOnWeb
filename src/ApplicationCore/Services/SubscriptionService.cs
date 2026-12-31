using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscribes shoppers to plans. Every write follows the same order: claim it in our own store,
/// send it to the provider, record the result. The provider stays the source of truth for reads.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    /// <summary>
    /// How old a pending claim must be before it is treated as abandoned. It is well beyond the
    /// longest a request can spend on provider calls (each read and write is limited to 20 seconds).
    /// </summary>
    public static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(3);

    private readonly IBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly TimeProvider _clock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway gateway, IBillingClaimStore claims, TimeProvider clock,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _clock = clock;
        _logger = logger;
    }

    public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        _gateway.GetPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        // A read never creates the customer.
        var customer = await _gateway.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);

        return customer is null
            ? Array.Empty<CustomerSubscription>()
            : await _gateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        var catalog = await _gateway.GetPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(BillingFailure.PlanNotFound, "There is no subscription plan with that handle.");

        var claim = BillingClaim.ForSubscription(subscriber.Reference, plan.Handle, _clock.GetUtcNow());
        if (!await _claims.TryAcquireAsync(claim))
        {
            var existing = await SettleHeldClaimAsync(claim.Key, subscriber, plan, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            // The earlier claim was released as finished or abandoned.
            if (!await _claims.TryAcquireAsync(claim))
            {
                throw InProgress();
            }
        }

        var createSent = false;
        CustomerSubscription subscription;
        try
        {
            var customer = await EnsureCustomerAsync(subscriber, cancellationToken);

            var existing = await FindLiveAsync(customer.Id, plan.Handle, cancellationToken);
            if (existing is not null)
            {
                await _claims.CompleteAsync(claim.Key, claim.AttemptReference, existing.Id);
                return new SubscribeResult(existing, Created: false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            createSent = true;
            subscription = await _gateway.CreateSubscriptionAsync(customer.Id, plan.Handle, claim.AttemptReference);
        }
        catch (Exception ex) when (createSent && !IsKnownNotWritten(ex))
        {
            // The provider may have created it. Look for the reference we sent before answering.
            var found = await TryReadAsync(() =>
                _gateway.FindSubscriptionByReferenceAsync(claim.AttemptReference, CancellationToken.None));
            if (found is null)
            {
                _logger.LogWarning("Subscription attempt {Reference} has an unknown outcome: {Error}",
                    claim.AttemptReference, ex.Message);
                // The claim stays pending so the next request settles it instead of creating again.
                throw new BillingException(BillingFailure.OutcomeUnknown,
                    "We could not confirm whether the subscription was created. Check your subscriptions before trying again.",
                    ex);
            }

            subscription = found;
        }
        catch
        {
            await _claims.ReleaseAsync(claim.Key, claim.AttemptReference);
            throw;
        }

        await RecordAsync(claim, subscription.Id);
        _logger.LogInformation("Subscription {SubscriptionId} created for attempt {Reference}",
            subscription.Id!, claim.AttemptReference);

        return new SubscribeResult(subscription, Created: true);
    }

    /// <summary>
    /// Works out what became of the request that holds a claim. Returns the subscription when there is
    /// one, or null after releasing a claim that no longer stands for anything.
    /// </summary>
    private async Task<SubscribeResult?> SettleHeldClaimAsync(string key, Subscriber subscriber,
        SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        var held = await _claims.GetAsync(key);
        if (held is null)
        {
            return null;
        }

        var customer = await _gateway.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is not null)
        {
            var live = await FindLiveAsync(customer.Id, plan.Handle, cancellationToken);
            if (live is not null)
            {
                if (held.Status == BillingClaimStatus.Pending)
                {
                    await RecordAsync(held, live.Id);
                }

                return new SubscribeResult(live, Created: false);
            }
        }

        if (held.Status == BillingClaimStatus.Pending)
        {
            var attempt = await _gateway.FindSubscriptionByReferenceAsync(held.AttemptReference, cancellationToken);
            if (attempt is { IsLive: true })
            {
                await RecordAsync(held, attempt.Id);
                return new SubscribeResult(attempt, Created: false);
            }

            if (attempt is null && !IsStale(held))
            {
                throw InProgress();
            }
        }

        await _claims.ReleaseAsync(held.Key, held.AttemptReference);
        return null;
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _gateway.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var claim = BillingClaim.ForCustomer(subscriber.Reference, _clock.GetUtcNow());
        if (!await _claims.TryAcquireAsync(claim))
        {
            var held = await _claims.GetAsync(claim.Key);
            if (held is not null && !IsStale(held))
            {
                throw InProgress();
            }

            if (held is not null)
            {
                await _claims.ReleaseAsync(held.Key, held.AttemptReference);
            }

            if (!await _claims.TryAcquireAsync(claim))
            {
                throw InProgress();
            }
        }

        var keepClaim = false;
        try
        {
            // Another request may have finished creating it between the first read and the claim.
            customer = await _gateway.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await _gateway.CreateCustomerAsync(subscriber);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // The provider keeps references unique, so a refusal can mean the customer is already there.
                customer = await _gateway.FindCustomerByReferenceAsync(subscriber.Reference, CancellationToken.None);
                if (customer is not null)
                {
                    return customer;
                }

                throw;
            }
            catch (Exception ex) when (!IsKnownNotWritten(ex))
            {
                customer = await TryReadAsync(() =>
                    _gateway.FindCustomerByReferenceAsync(subscriber.Reference, CancellationToken.None));
                if (customer is not null)
                {
                    return customer;
                }

                keepClaim = true;
                _logger.LogWarning("Customer creation for claim attempt {Reference} has an unknown outcome: {Error}",
                    claim.AttemptReference, ex.Message);
                throw new BillingException(BillingFailure.OutcomeUnknown,
                    "We could not confirm your billing account was created. Please try again in a few minutes.", ex);
            }
        }
        finally
        {
            if (!keepClaim)
            {
                await _claims.ReleaseAsync(claim.Key, claim.AttemptReference);
            }
        }
    }

    private async Task<CustomerSubscription?> FindLiveAsync(int customerId, string planHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _gateway.ListSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(s => s.IsLive && s.IsForPlan(planHandle));
    }

    private async Task RecordAsync(BillingClaim claim, int? subscriptionId)
    {
        try
        {
            await _claims.CompleteAsync(claim.Key, claim.AttemptReference, subscriptionId);
        }
        catch (Exception ex)
        {
            // The subscription exists at the provider. A claim left pending is settled by the next request.
            _logger.LogWarning("Could not record subscription {SubscriptionId} against claim attempt {Reference}: {Error}",
                subscriptionId!, claim.AttemptReference, ex.Message);
        }
    }

    private async Task<T?> TryReadAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not re-read the billing provider after a failed write: {Error}", ex.Message);
            return null;
        }
    }

    private bool IsStale(BillingClaim claim) => _clock.GetUtcNow() - claim.CreatedAt >= StaleClaimAge;

    private static bool IsKnownNotWritten(Exception ex) =>
        ex is BillingException billing && billing.Failure != BillingFailure.OutcomeUnknown;

    private static BillingException InProgress() =>
        new(BillingFailure.InProgress, "A subscription request for this account is already being processed.");
}
