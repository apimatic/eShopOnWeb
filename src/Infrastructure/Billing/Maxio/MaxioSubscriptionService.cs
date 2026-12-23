using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Subscription billing with Maxio as the only system of record: nothing is stored locally.
/// <para>
/// Idempotency rests on Maxio allowing each customer reference, and each subscription reference, to be
/// used once per site. References are derived from the user and the plan, so duplicate requests compete
/// for the same reference and Maxio lets exactly one through, however many app instances are running.
/// </para>
/// </summary>
internal class MaxioSubscriptionService : ISubscriptionService
{
    private const int MaxCreateAttempts = 2;
    private const int MaxReads = 10;
    private const string SiteCacheKey = "maxio-site";

    private static readonly TimeSpan _settleDelay = TimeSpan.FromMilliseconds(500);

    // End-of-life states from which a new subscription may be started. Everything else, including states
    // added by Maxio later, counts as current: showing an existing subscription beats billing twice.
    // on_hold and suspended are absent because those subscriptions can resume billing.
    private static readonly HashSet<string> _endedStates =
        new(StringComparer.OrdinalIgnoreCase) { "canceled", "expired", "failed_to_create", "trial_ended" };

    private readonly MaxioClient _maxio;
    private readonly IOptions<MaxioOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioClient maxio, IOptions<MaxioOptions> options, IMemoryCache cache,
        ILogger<MaxioSubscriptionService> logger)
    {
        _maxio = maxio;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        TranslateErrorsAsync<IReadOnlyList<SubscriptionPlan>>(async () =>
        {
            var products = await GetProductsAsync(cancellationToken);
            var site = await TryGetSiteAsync(cancellationToken);
            return products.Select(p => ToPlan(p, site?.Currency)).OrderBy(p => p.Price).ToList();
        });

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default) =>
        TranslateErrorsAsync<IReadOnlyList<CustomerSubscription>>(async () =>
        {
            var customer = await _maxio.FindCustomerAsync(CustomerReference(subscriber), cancellationToken);
            if (customer is null)
            {
                return Array.Empty<CustomerSubscription>();
            }

            var subscriptions = await _maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
            return subscriptions.OrderByDescending(s => s.CreatedAt).Select(ToCustomerSubscription).ToList();
        });

    public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default) =>
        TranslateErrorsAsync(async () =>
        {
            // Looking the plan up in the configured family keeps other products on the site out of reach.
            var plan = (await GetProductsAsync(cancellationToken))
                .FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
                ?? throw new SubscriptionBillingException(SubscriptionBillingError.PlanNotFound,
                    "The requested subscription plan does not exist.");

            // Maxio does not enforce this for invoice-collected subscriptions, so it has to be checked here.
            if (plan.RequireCreditCard == true)
            {
                throw new SubscriptionBillingException(SubscriptionBillingError.PaymentMethodRequired,
                    "This plan requires a payment method, which cannot be collected here.");
            }

            var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
            return await EnsureSubscriptionAsync(subscriber, customer, plan, cancellationToken);
        });

    private async Task<MaxioCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(subscriber);
        var existing = await _maxio.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            // Maxio requires both names, and eShopOnWeb accounts have none.
            var customer = await _maxio.CreateCustomerAsync(
                new CreateCustomer(subscriber.Email.Split('@')[0], "Customer", subscriber.Email, reference), cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId}", customer.Id);
            return customer;
        }
        catch (MaxioApiException ex) when (ex.IsRejection || ex.IsOutcomeUnknown)
        {
            // Either a concurrent request took the reference first or the outcome is unclear. Maxio knows.
            var winner = await _maxio.FindCustomerAsync(reference, cancellationToken);
            if (winner is null)
            {
                throw;
            }
            return winner;
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(
        Subscriber subscriber, MaxioCustomer customer, MaxioProduct plan, CancellationToken cancellationToken)
    {
        var collectionMethod = await GetInvoiceCollectionMethodAsync(cancellationToken);
        string? rejectedReference = null;
        MaxioApiException? lastError = null;
        var createAttempts = 0;

        for (var read = 1; ; read++)
        {
            var subscriptions = await _maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
            var current = subscriptions.FirstOrDefault(s =>
                string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) && !HasEnded(s));

            // A pending subscription is one a concurrent request is still creating. It has no billing date
            // yet and could still fail, so give it a moment to settle before reporting it.
            if (current is not null && (current.State != "pending" || read >= MaxReads))
            {
                return new SubscribeResult(ToCustomerSubscription(current), AlreadySubscribed: true);
            }

            if (current is null)
            {
                var reference = NextSubscriptionReference(subscriber, plan, subscriptions);

                // Refused, yet no subscription holds the reference: the refusal was about something else.
                if (reference == rejectedReference || createAttempts == MaxCreateAttempts)
                {
                    throw lastError!;
                }

                try
                {
                    createAttempts++;
                    var created = await _maxio.CreateSubscriptionAsync(
                        new CreateSubscription(plan.Handle!, customer.Id, reference, collectionMethod), cancellationToken);
                    _logger.LogInformation("Created Maxio subscription {SubscriptionId} to plan {PlanHandle} for customer {CustomerId}",
                        created.Id, plan.Handle, customer.Id);
                    return new SubscribeResult(ToCustomerSubscription(created), AlreadySubscribed: false);
                }
                catch (MaxioApiException ex) when (ex.IsRejection || ex.IsOutcomeUnknown)
                {
                    // Re-read before trying again. Sending the same reference again is safe even if the
                    // first request is still being processed, because Maxio accepts it only once.
                    _logger.LogInformation("Creating a subscription for customer {CustomerId} did not complete, re-reading state: {Error}",
                        customer.Id, ex.Message);
                    lastError = ex;
                    rejectedReference = ex.IsRejection ? reference : null;
                }
            }

            await Task.Delay(_settleDelay, cancellationToken);
        }
    }

    /// <summary>
    /// The user's first unused reference for the plan. An ended subscription keeps its reference, so
    /// subscribing again moves on to the next number.
    /// </summary>
    private static string NextSubscriptionReference(Subscriber subscriber, MaxioProduct plan, IEnumerable<MaxioSubscription> subscriptions)
    {
        var used = subscriptions.Select(s => s.Reference).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var prefix = $"{CustomerReference(subscriber)}:{plan.Handle}";
        var number = 1;
        while (used.Contains($"{prefix}:{number}"))
        {
            number++;
        }
        return $"{prefix}:{number}";
    }

    /// <summary>
    /// Built from the user name rather than the Identity user id because the name is what the token
    /// carries, what baskets and orders are keyed by, and what survives an in-memory database restart.
    /// </summary>
    private static string CustomerReference(Subscriber subscriber) =>
        $"eshoponweb:{subscriber.UserName.Trim().ToLowerInvariant()}";

    private async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsAsync(_options.Value.ProductFamilyHandle!, cancellationToken);
        if (products is null)
        {
            _logger.LogError("The Maxio site has no product family matching {Key}", "Maxio:ProductFamilyHandle");
            throw new SubscriptionBillingException(SubscriptionBillingError.NotConfigured, NotConfiguredMessage);
        }

        // Products are addressed by handle, so one without a handle cannot be offered.
        return products.Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle)).ToList();
    }

    /// <summary>
    /// Shoppers have no card on file, so their subscriptions are invoiced: Maxio refuses to create an
    /// automatically collected subscription that has a balance and no payment method. The name of the
    /// invoiced method depends on the site's billing architecture.
    /// </summary>
    private async Task<string> GetInvoiceCollectionMethodAsync(CancellationToken cancellationToken) =>
        (await TryGetSiteAsync(cancellationToken))?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";

    /// <summary>Site settings rarely change and only refine results, so they are cached and allowed to be missing.</summary>
    private async Task<MaxioSite?> TryGetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out MaxioSite? site))
        {
            return site;
        }

        try
        {
            site = await _maxio.GetSiteAsync(cancellationToken);
            return _cache.Set(SiteCacheKey, site, TimeSpan.FromHours(1));
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site settings");
            return null;
        }
    }

    private static bool HasEnded(MaxioSubscription subscription) =>
        subscription.State is not null && _endedStates.Contains(subscription.State);

    private static SubscriptionPlan ToPlan(MaxioProduct product, string? currency) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        Price = ToAmount(product.PriceInCents),
        Currency = currency,
        Interval = product.Interval ?? 1,
        IntervalUnit = product.IntervalUnit,
        SetupFee = ToAmount(product.InitialChargeInCents),
        TrialPrice = product.TrialInterval is null ? null : ToAmount(product.TrialPriceInCents),
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialInterval is null ? null : product.TrialIntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard == true
    };

    private static CustomerSubscription ToCustomerSubscription(MaxioSubscription subscription)
    {
        // Maxio keeps reporting an assessment date on subscriptions that will never be charged again.
        var willRenew = !HasEnded(subscription) && subscription.CancelAtEndOfPeriod != true;

        return new CustomerSubscription
        {
            Id = subscription.Id,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            Price = ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents),
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            State = subscription.State ?? "unknown",
            NextBillingDate = willRenew
                ? (subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt)?.ToUniversalTime()
                : null,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod == true,
            CreatedAt = subscription.CreatedAt?.ToUniversalTime()
        };
    }

    private static decimal ToAmount(long? cents) => (cents ?? 0) / 100m;

    private const string NotConfiguredMessage = "Subscription billing is not available because it is not configured correctly.";

    /// <summary>Turns provider failures into errors that are safe to show, and logs the detail.</summary>
    private async Task<T> TranslateErrorsAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation();
        }
        catch (OptionsValidationException ex)
        {
            _logger.LogError("Maxio billing is not configured: {Failures}", string.Join(" ", ex.Failures));
            throw new SubscriptionBillingException(SubscriptionBillingError.NotConfigured, NotConfiguredMessage, ex);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogError(ex, "Maxio billing operation failed");

            if (ex.IsThrottled || ex.IsOutcomeUnknown)
            {
                throw new SubscriptionBillingException(SubscriptionBillingError.Unavailable,
                    "Subscription billing is temporarily unavailable. Please try again later.", ex) { RetryAfter = ex.RetryAfter };
            }

            throw ex switch
            {
                { IsRejection: true } => new SubscriptionBillingException(SubscriptionBillingError.Rejected,
                    "The billing system did not accept this request.", ex),
                { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => new SubscriptionBillingException(
                    SubscriptionBillingError.NotConfigured, NotConfiguredMessage, ex),
                _ => new SubscriptionBillingException(SubscriptionBillingError.ProviderError,
                    "The billing system returned an unexpected response.", ex)
            };
        }
    }
}
