using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscription billing with Maxio as the system of record: everything returned is read from Maxio.
/// The only local state is the claim that keeps concurrent requests from creating the same object twice.
/// </summary>
internal sealed class MaxioSubscriptionBillingService(
    MaxioGateway maxio,
    IBillingClaimStore claims,
    BillingTimings timings,
    TimeProvider timeProvider,
    ILogger<MaxioSubscriptionBillingService> logger) : ISubscriptionBillingService
{
    private const int MaxSubscribeRounds = 3;

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken = default) =>
        WithinAsync(timings.ReadBudget, cancellationToken, async ct =>
        {
            var (products, isTruncated, site) = await ReadCatalogAsync(ct);
            var plans = products
                .Where(product => !string.IsNullOrEmpty(product.Handle))
                .Select(product => new SubscriptionPlan(
                    product.Handle!,
                    product.Name ?? product.Handle!,
                    product.Description,
                    ToAmount(product.PriceInCents) ?? 0m,
                    site?.Currency,
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard == true))
                .OrderBy(plan => plan.Price)
                .ToList();
            return new SubscriptionPlanList(plans, isTruncated);
        });

    public Task<IReadOnlyList<UserSubscription>> ListSubscriptionsAsync(BillingUser user, CancellationToken cancellationToken = default) =>
        WithinAsync<IReadOnlyList<UserSubscription>>(timings.ReadBudget, cancellationToken, async ct =>
        {
            var customer = await maxio.FindCustomerAsync(MaxioReferences.Customer(user), ct);
            if (customer?.Id is not int customerId)
            {
                return [];
            }

            var subscriptions = await maxio.ListSubscriptionsAsync(customerId, ct);
            return subscriptions.OrderByDescending(subscription => subscription.CreatedAt).Select(ToUserSubscription).ToList();
        });

    public Task<SubscribeResult> SubscribeAsync(BillingUser user, string planHandle, CancellationToken cancellationToken = default) =>
        WithinAsync(timings.SubscribeBudget, cancellationToken, async ct =>
        {
            var (products, isTruncated, site) = await ReadCatalogAsync(ct);
            var plan = SelectPlan(products, isTruncated, planHandle);
            var customerId = await EnsureCustomerAsync(user, ct);
            var prefix = MaxioReferences.SubscriptionPrefix(user, plan.Handle!);

            for (var round = 1; round <= MaxSubscribeRounds; round++)
            {
                var subscriptions = await maxio.ListSubscriptionsAsync(customerId, ct);
                var current = subscriptions.FirstOrDefault(s => s.Product?.Handle == plan.Handle && !HasEnded(s));
                if (current != null)
                {
                    current = await WaitWhilePendingAsync(current, ct);
                    if (!HasEnded(current))
                    {
                        return new SubscribeResult(ToUserSubscription(current), AlreadySubscribed: true);
                    }

                    // Its creation failed after all.
                    continue;
                }

                // Concurrent requests see the same subscriptions, so they compute the same reference and meet at the claim.
                var number = 1 + subscriptions.Select(s => MaxioReferences.NumberOf(s.Reference, prefix)).DefaultIfEmpty(0).Max();
                var reference = MaxioReferences.Subscription(prefix, number);

                var (subscription, created) = await CreateOnceAsync(
                    reference,
                    find: token => maxio.FindSubscriptionAsync(reference, token),
                    create: () => maxio.CreateSubscriptionAsync(new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        Reference = reference,
                        PaymentCollectionMethod = InvoiceMethodFor(site)
                    }),
                    idOf: s => s.Id,
                    ct);
                subscription = await WaitWhilePendingAsync(subscription, ct);

                if (created && subscription.State == SubscriptionState.FailedToCreate)
                {
                    logger.LogWarning("Maxio created subscription {SubscriptionId} in a failed state", subscription.Id);
                    throw new BillingException(BillingError.Rejected, "The billing provider could not start the subscription.");
                }

                if (created || !HasEnded(subscription))
                {
                    return new SubscribeResult(ToUserSubscription(subscription), AlreadySubscribed: !created);
                }

                // The reference belongs to a subscription that has ended since the list was read: use the next number.
            }

            throw InProgress();
        });

    /// <summary>
    /// Maxio already shows a subscription while it is still creating it, without a billing date. A duplicate
    /// request would confirm that half-finished state, so give it a moment to settle.
    /// </summary>
    private async Task<Subscription> WaitWhilePendingAsync(Subscription subscription, CancellationToken ct)
    {
        var waitingSince = timeProvider.GetTimestamp();
        try
        {
            while (subscription.State == SubscriptionState.Pending &&
                   subscription.Reference != null &&
                   timeProvider.GetElapsedTime(waitingSince) < timings.ClaimWait)
            {
                await Task.Delay(timings.ClaimPollInterval, timeProvider, ct);
                subscription = await maxio.FindSubscriptionAsync(subscription.Reference, ct) ?? subscription;
            }
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            // The subscription exists, so report it as last seen rather than fail.
            logger.LogWarning("Could not follow pending subscription {SubscriptionId} to its final state", subscription.Id);
        }

        return subscription;
    }

    /// <summary>Only plans this shop lists can be subscribed to; existing somewhere on the Maxio site is not enough.</summary>
    private static Product SelectPlan(IReadOnlyList<Product> products, bool isTruncated, string planHandle)
    {
        var plan = products.FirstOrDefault(product => string.Equals(product.Handle, planHandle, StringComparison.Ordinal));
        if (plan == null)
        {
            throw isTruncated
                ? new BillingException(BillingError.ProviderFailure, "The plan could not be verified.")
                : new BillingException(BillingError.PlanNotFound, "The requested subscription plan does not exist.");
        }

        if (plan.RequireCreditCard == true)
        {
            throw new BillingException(BillingError.Rejected, "This plan requires a payment method, which cannot be provided here.");
        }

        return plan;
    }

    private async Task<int> EnsureCustomerAsync(BillingUser user, CancellationToken ct)
    {
        var reference = MaxioReferences.Customer(user);
        var customer = await maxio.FindCustomerAsync(reference, ct);
        if (customer == null)
        {
            // Accounts hold no personal name, but Maxio requires one.
            var firstName = user.UserName.Split('@')[0];
            (customer, _) = await CreateOnceAsync(
                reference,
                find: token => maxio.FindCustomerAsync(reference, token),
                create: () => maxio.CreateCustomerAsync(new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(firstName) ? "eShop" : firstName,
                    LastName = "Customer",
                    Email = user.Email,
                    Reference = reference
                }),
                idOf: c => c.Id,
                ct);
        }

        return customer.Id ?? throw new BillingException(BillingError.ProviderFailure, "The billing provider returned an unexpected response.");
    }

    /// <summary>
    /// Creates the object with this reference, unless it exists or another request is creating it.
    /// Order: claim, call Maxio, record the result.
    /// </summary>
    private async Task<(T Value, bool Created)> CreateOnceAsync<T>(
        string reference, Func<CancellationToken, Task<T?>> find, Func<Task<T>> create, Func<T, int?> idOf, CancellationToken ct)
        where T : class
    {
        var waitingSince = timeProvider.GetTimestamp();
        while (true)
        {
            var (claim, acquired) = await claims.TryAcquireAsync(reference);
            if (acquired)
            {
                return await CreateClaimedAsync(claim, find, create, idOf);
            }

            var existing = await find(ct);
            if (existing != null)
            {
                if (claim.Status != BillingClaimStatus.Completed)
                {
                    await RecordAsync(claim, () => claims.CompleteAsync(claim, IdText(idOf(existing))));
                }

                return (existing, false);
            }

            if (timeProvider.GetUtcNow() - claim.ClaimedAt >= timings.ClaimLease)
            {
                logger.LogWarning("Taking over the abandoned billing claim {Reference}, which was {Status}", reference, claim.Status);
                var taken = await claims.TryTakeOverAsync(claim);
                if (taken != null)
                {
                    return await CreateClaimedAsync(taken, find, create, idOf);
                }
            }
            else if (claim.Status == BillingClaimStatus.OutcomeUnknown)
            {
                throw OutcomeUnknown();
            }

            if (timeProvider.GetElapsedTime(waitingSince) >= timings.ClaimWait)
            {
                logger.LogWarning("Gave up waiting for the request that holds billing claim {Reference}", reference);
                throw InProgress();
            }

            await Task.Delay(timings.ClaimPollInterval, timeProvider, ct);
        }
    }

    /// <summary>From here on nothing depends on the caller: a disconnect must not leave a write unrecorded.</summary>
    private async Task<(T Value, bool Created)> CreateClaimedAsync<T>(
        BillingClaim claim, Func<CancellationToken, Task<T?>> find, Func<Task<T>> create, Func<T, int?> idOf)
        where T : class
    {
        T value;
        try
        {
            value = await create();
        }
        catch (WriteOutcomeUnknownException ex)
        {
            logger.LogWarning(ex, "The outcome of creating {Reference} at Maxio is unknown; looking it up", claim.Reference);
            var landed = await TryFindAsync(claim.Reference, find);
            if (landed == null)
            {
                await RecordAsync(claim, () => claims.MarkOutcomeUnknownAsync(claim));
                throw OutcomeUnknown(ex);
            }

            value = landed;
        }
        catch (BillingException ex)
        {
            // Refused. Maxio also refuses a customer reference that is already in use, so the object may exist.
            var existing = ex.Error == BillingError.Rejected ? await TryFindAsync(claim.Reference, find) : null;
            if (existing == null)
            {
                await RecordAsync(claim, () => claims.ReleaseAsync(claim));
                throw;
            }

            await RecordAsync(claim, () => claims.CompleteAsync(claim, IdText(idOf(existing))));
            return (existing, false);
        }

        await RecordAsync(claim, () => claims.CompleteAsync(claim, IdText(idOf(value))));
        logger.LogInformation("Created {Reference} at Maxio with id {MaxioId}", claim.Reference, idOf(value));
        return (value, true);
    }

    private async Task<T?> TryFindAsync<T>(string reference, Func<CancellationToken, Task<T?>> find) where T : class
    {
        using var deadline = new CancellationTokenSource(timings.SettleBudget, timeProvider);
        try
        {
            return await find(deadline.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not look up {Reference} at Maxio", reference);
            return null;
        }
    }

    /// <summary>
    /// Updates a claim after Maxio has answered. A database failure must not turn that answer into an error:
    /// the claim then simply expires, and the next request settles it by looking the reference up.
    /// </summary>
    private async Task RecordAsync(BillingClaim claim, Func<Task> update)
    {
        try
        {
            await update();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not update the billing claim {Reference}", claim.Reference);
        }
    }

    private async Task<(IReadOnlyList<Product> Products, bool IsTruncated, Site? Site)> ReadCatalogAsync(CancellationToken ct)
    {
        var siteTask = TryReadSiteAsync(ct);
        var (products, isTruncated) = await maxio.ListProductsAsync(ct);
        return (products, isTruncated, await siteTask);
    }

    /// <summary>The site only adds the currency and the invoicing type, so its absence is not worth failing for.</summary>
    private async Task<Site?> TryReadSiteAsync(CancellationToken ct)
    {
        try
        {
            return await maxio.ReadSiteAsync(ct);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            logger.LogWarning("The Maxio site could not be read; continuing without its currency and invoicing type");
            return null;
        }
    }

    private async Task<T> WithinAsync<T>(TimeSpan budget, CancellationToken caller, Func<CancellationToken, Task<T>> action)
    {
        using var deadline = new CancellationTokenSource(budget, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, deadline.Token);
        try
        {
            return await action(linked.Token);
        }
        catch (OperationCanceledException ex) when (!caller.IsCancellationRequested)
        {
            logger.LogWarning("Maxio did not answer within {Budget}", budget);
            throw new BillingException(BillingError.Unavailable, "Billing is temporarily unavailable. Please try again later.", ex);
        }
    }

    /// <summary>
    /// No card is collected, so Maxio invoices the customer instead of charging automatically.
    /// The method's name depends on the site's invoicing architecture.
    /// </summary>
    private static CollectionMethod InvoiceMethodFor(Site? site) =>
        site?.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;

    /// <summary>On-hold and suspended subscriptions can become active again, and unknown states may too, so they do not count as ended.</summary>
    private static bool HasEnded(Subscription subscription) =>
        subscription.State == SubscriptionState.Canceled ||
        subscription.State == SubscriptionState.Expired ||
        subscription.State == SubscriptionState.FailedToCreate ||
        subscription.State == SubscriptionState.TrialEnded;

    private static UserSubscription ToUserSubscription(Subscription subscription) => new(
        IdText(subscription.Id),
        subscription.Product?.Handle,
        subscription.Product?.Name,
        ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents),
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit?.Value,
        subscription.State?.Value ?? "unknown",
        HasEnded(subscription) ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        subscription.CreatedAt,
        subscription.CancelAtEndOfPeriod == true);

    private static decimal? ToAmount(long? cents) => cents / 100m;

    private static string IdText(int? id) => id?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    private static BillingException InProgress() =>
        new(BillingError.InProgress, "This subscription is already being processed. Please check your subscriptions in a moment.");

    private static BillingException OutcomeUnknown(Exception? ex = null) =>
        new(BillingError.OutcomeUnknown, "The subscription could not be confirmed yet. Please check your subscriptions in a few minutes.", ex);
}
