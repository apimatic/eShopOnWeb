using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscription billing with Maxio as the system of record; nothing is mirrored in the local database.
/// <para>
/// Shoppers are tied to Maxio through "reference" values derived from their user name. Maxio guarantees
/// references are unique, so every instance of this app competing to create the same customer or subscription
/// computes the same reference, exactly one succeeds, and the others pick up its result.
/// </para>
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-shopper:";
    private const string SubscriptionReferencePrefix = "eshop-subscription:";
    private const int MaxSubscribeAttempts = 10;
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(500);

    // Subscribing does not capture a card, and Maxio refuses "automatic" collection without one for any plan
    // that has a balance due at signup. "remittance" bills the shopper by invoice instead.
    private const string InvoiceCollectionMethod = "remittance";

    // The spec's "End of Life" states, minus those a subscription can come back from by itself or by paying
    // (on_hold, suspended). Any other state means the shopper still holds the plan.
    private static readonly HashSet<string> _endedStates =
        new(StringComparer.OrdinalIgnoreCase) { "canceled", "expired", "failed_to_create", "trial_ended" };

    private readonly MaxioClient _client;
    private readonly SubscriberLock _subscriberLock;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioClient client, SubscriberLock subscriberLock, IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _subscriberLock = subscriberLock;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _client.ListProductsAsync(_options.ProductFamilyHandle!, cancellationToken);

        // Handles are optional in Maxio, but without one a plan has no stable identifier to subscribe with.
        return products
            .Where(product => !string.IsNullOrEmpty(product.Handle) && product.ArchivedAt is null)
            .OrderBy(product => product.PriceInCents)
            .Select(ToPlan)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        var customerReference = GetCustomerReference(subscriber);
        using var _ = await _subscriberLock.AcquireAsync(customerReference, cancellationToken);

        var plansTask = ListPlansAsync(cancellationToken);
        var customerTask = _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        await Task.WhenAll(plansTask, customerTask);

        var plan = (await plansTask).FirstOrDefault(plan => SameValue(plan.Handle, planHandle))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);
        var customer = await customerTask ?? await CreateCustomerAsync(subscriber, customerReference, cancellationToken);

        for (var attempt = 1; ; attempt++)
        {
            var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = subscriptions.FirstOrDefault(subscription =>
                SameValue(subscription.Product?.Handle, plan.Handle) && !HasEnded(subscription));
            var isLastAttempt = attempt == MaxSubscribeAttempts;

            // "pending" is Maxio's transient state while a subscription is being created, before its billing
            // dates are known. Another instance is at it, so give it a moment to settle.
            if (existing is not null && (isLastAttempt || !SameValue(existing.State, "pending")))
            {
                return new SubscribeResult(ToSubscription(existing), Created: false);
            }

            if (existing is null)
            {
                try
                {
                    var created = await _client.CreateSubscriptionAsync(new MaxioCreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        Reference = GetNextSubscriptionReference(customer.Id, plan.Handle, subscriptions),

                        // Invoicing would sidestep the card a plan insists on, so leave those to the site's
                        // default collection method and let Maxio decide.
                        PaymentCollectionMethod = plan.RequiresPaymentMethod ? null : InvoiceCollectionMethod
                    }, cancellationToken);

                    _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}",
                        created.Id, customer.Id, plan.Handle);
                    return new SubscribeResult(ToSubscription(created), Created: true);
                }
                catch (BillingRejectedException ex) when (IsReferenceTaken(ex))
                {
                    // Another instance is creating this very subscription. Look again until it shows up; should
                    // that creation fail, its reference becomes available and the next attempt takes over.
                    if (isLastAttempt)
                    {
                        throw new BillingProviderException(
                            "Another request to subscribe to this plan is still in progress. It is safe to retry the request.",
                            isTransient: true, ex);
                    }
                }
            }

            await Task.Delay(_pollInterval, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customer = await _client.FindCustomerByReferenceAsync(GetCustomerReference(subscriber), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<ShopperSubscription>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt)
            .Select(ToSubscription)
            .ToList();
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(Subscriber subscriber, string reference, CancellationToken cancellationToken)
    {
        try
        {
            var customer = await _client.CreateCustomerAsync(new MaxioCreateCustomer
            {
                // Maxio requires a name, which eShopOnWeb does not collect.
                FirstName = subscriber.Email.Split('@')[0],
                LastName = "Shopper",
                Email = subscriber.Email,
                Reference = reference
            }, cancellationToken);

            _logger.LogInformation("Created Maxio customer {CustomerId}", customer.Id);
            return customer;
        }
        catch (BillingRejectedException ex) when (IsReferenceTaken(ex))
        {
            // Another instance created the customer after we looked for it.
            return await _client.FindCustomerByReferenceAsync(reference, cancellationToken)
                ?? throw new BillingProviderException("The billing account is still being created. It is safe to retry the request.",
                    isTransient: true, ex);
        }
    }

    // User names, unlike user ids, survive the in-memory identity store being re-seeded on every start.
    private static string GetCustomerReference(Subscriber subscriber) =>
        CustomerReferencePrefix + subscriber.UserName.ToLowerInvariant();

    /// <summary>
    /// A subscription keeps its reference after it has ended, so each re-subscription to a plan needs the next
    /// sequence number. Deriving it from Maxio's own list keeps it identical for all concurrent requests.
    /// </summary>
    private static string GetNextSubscriptionReference(long customerId, string planHandle, IReadOnlyList<MaxioSubscription> subscriptions)
    {
        var used = subscriptions.Select(subscription => subscription.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var sequence = 1; ; sequence++)
        {
            var reference = $"{SubscriptionReferencePrefix}{customerId}:{planHandle}:{sequence}";
            if (!used.Contains(reference))
            {
                return reference;
            }
        }
    }

    // Maxio reports the conflict only as text: "Reference: must be unique - that value has been taken."
    private static bool IsReferenceTaken(BillingRejectedException exception) =>
        exception.Errors.Any(error => error.StartsWith("Reference:", StringComparison.OrdinalIgnoreCase)
            && error.Contains("taken", StringComparison.OrdinalIgnoreCase));

    private static bool HasEnded(MaxioSubscription subscription) =>
        subscription.State is not null && _endedStates.Contains(subscription.State);

    private static bool SameValue(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static SubscriptionPlan ToPlan(MaxioProduct product) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        Price = ToAmount(product.PriceInCents),
        Interval = product.Interval ?? 1,
        IntervalUnit = product.IntervalUnit,
        SetupFee = product.InitialChargeInCents is { } setupFee ? ToAmount(setupFee) : null,
        TrialPrice = product.TrialPriceInCents is { } trialPrice ? ToAmount(trialPrice) : null,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static ShopperSubscription ToSubscription(MaxioSubscription subscription)
    {
        // Maxio keeps reporting an assessment date for subscriptions that will not be billed again.
        var willBeBilled = !HasEnded(subscription) && subscription.CancelAtEndOfPeriod != true;

        return new ShopperSubscription
        {
            Id = subscription.Id,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            Price = ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            State = subscription.State ?? "unknown",
            NextBillingDate = willBeBilled ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null,
            CreatedAt = subscription.CreatedAt,
            CanceledAt = subscription.CanceledAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
        };
    }

    private static decimal ToAmount(long cents) => cents / 100m;
}
