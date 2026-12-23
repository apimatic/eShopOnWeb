using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionService"/> backed by Maxio Advanced Billing, which is the system of record: plans,
/// customers and subscriptions are always read from Maxio and nothing is mirrored into the eShopOnWeb
/// database, so the picture stays correct across restarts and across application instances.
/// </summary>
/// <remarks>
/// <para><b>Identity.</b> The shopper is tied to a Maxio customer through the customer <c>reference</c>
/// (<see cref="CustomerReferencePrefix"/> + buyer id). Maxio enforces that a reference is unique per site.</para>
/// <para><b>Idempotency.</b> Subscribing is "ensure", not "create":
/// <list type="number">
/// <item>requests of one shopper are serialised in-process (<see cref="KeyedAsyncLock"/>);</item>
/// <item>the customer is looked up by reference before it is created, and a creation that loses a race to
/// another instance falls back to the lookup;</item>
/// <item>an ongoing subscription to the plan is returned as-is;</item>
/// <item>a new subscription carries a deterministic <c>reference</c>, which Maxio also enforces as unique, so
/// even two application instances racing each other cannot enrol the shopper twice - the loser gets a
/// <c>422</c> and returns the winner's subscription.</item>
/// </list></para>
/// </remarks>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    /// <summary>Namespace of the customer references this application owns on the Maxio site.</summary>
    public const string CustomerReferencePrefix = "eshoponweb-buyer:";

    /// <summary>Namespace of the subscription references this application owns on the Maxio site.</summary>
    public const string SubscriptionReferencePrefix = "eshoponweb-sub:";

    /// <summary>
    /// Spec enum <c>Collection-Method</c>. This flow captures no payment method, so the subscription is billed by
    /// invoice; with <c>automatic</c> collection Maxio refuses a signup that has no payment profile on file.
    /// </summary>
    private const string InvoiceCollectionMethod = "remittance";

    private const int MaxPages = 50;
    private static readonly TimeSpan SiteCurrencyLifetime = TimeSpan.FromMinutes(10);

    private readonly IMaxioClient _client;
    private readonly IOptionsMonitor<MaxioOptions> _options;
    private readonly KeyedAsyncLock _locks;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioClient client,
        IOptionsMonitor<MaxioOptions> options,
        KeyedAsyncLock locks,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options;
        _locks = locks;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var settings = ResolveSettings();
        try
        {
            var currency = GetSiteCurrencyAsync(settings, cancellationToken);
            var products = await ListFamilyProductsAsync(settings, cancellationToken);
            return ToPlans(products, await currency);
        }
        catch (Exception exception) when (Translate(exception) is { } translated)
        {
            throw translated;
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, PlanSelector plan, CancellationToken cancellationToken = default)
    {
        var settings = ResolveSettings();
        try
        {
            // Resolving the plan against the configured family is also the authorisation check: a shopper can
            // only be enrolled in a product this deployment offers, never in an arbitrary product of the site.
            var product = (await ListFamilyProductsAsync(settings, cancellationToken)).FirstOrDefault(candidate => Selects(plan, candidate))
                ?? throw new SubscriptionPlanNotFoundException(plan.ToString());

            var customerReference = CustomerReferenceFor(subscriber);
            using (await _locks.AcquireAsync(customerReference, cancellationToken))
            {
                var customer = await EnsureCustomerAsync(subscriber, customerReference, cancellationToken);
                var subscriptions = await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

                var ongoing = subscriptions
                    .Where(subscription => IsFor(subscription, product) && !SubscriptionStates.IsEnded(subscription.State))
                    .OrderByDescending(subscription => subscription.Id)
                    .FirstOrDefault();
                if (ongoing is not null)
                {
                    _logger.LogInformation("Maxio customer {CustomerId} already holds subscription {SubscriptionId} ({State}) to product {ProductId}; returning it.",
                        customer.Id, ongoing.Id, ongoing.State, product.Id);
                    return new SubscribeResult(ToSubscription(ongoing), Created: false);
                }

                return await CreateSubscriptionAsync(customer, product, subscriptions, cancellationToken);
            }
        }
        catch (Exception exception) when (Translate(exception) is { } translated)
        {
            throw translated;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var settings = ResolveSettings();
        try
        {
            var customer = await _client.ReadCustomerByReferenceAsync(CustomerReferenceFor(subscriber), cancellationToken);
            if (customer is null)
            {
                // Never subscribed: reading must not create a customer as a side effect.
                return Array.Empty<Subscription>();
            }

            var subscriptions = await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            return subscriptions
                .Where(subscription => BelongsToFamily(subscription, settings.ProductFamilyHandle))
                .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(subscription => subscription.Id)
                .Select(ToSubscription)
                .ToList();
        }
        catch (Exception exception) when (Translate(exception) is { } translated)
        {
            throw translated;
        }
    }

    internal static string CustomerReferenceFor(Subscriber subscriber) => CustomerReferencePrefix + subscriber.BuyerId;

    /// <summary>
    /// The reference of the next subscription of a customer to a product. It is a pure function of what Maxio
    /// already holds - the customer, the product and the latest ended subscription to that product - so
    /// concurrent requests compute the same value and Maxio's uniqueness rule lets exactly one of them through,
    /// while a shopper who cancelled can still subscribe again (an ended subscription keeps its reference).
    /// </summary>
    internal static string SubscriptionReferenceFor(MaxioCustomer customer, MaxioProduct product, IEnumerable<MaxioSubscription> existing)
    {
        var predecessor = existing
            .Where(subscription => IsFor(subscription, product) && SubscriptionStates.IsEnded(subscription.State))
            .Select(subscription => subscription.Id)
            .DefaultIfEmpty(0)
            .Max();
        var planKey = string.IsNullOrWhiteSpace(product.Handle)
            ? "id-" + product.Id.ToString(CultureInfo.InvariantCulture)
            : product.Handle;

        return string.Create(CultureInfo.InvariantCulture, $"{SubscriptionReferencePrefix}{customer.Id}:{planKey}:{predecessor}");
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(Subscriber subscriber, string reference, CancellationToken cancellationToken)
    {
        var customer = await _client.ReadCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            customer = await _client.CreateCustomerAsync(
                new MaxioCreateCustomer
                {
                    FirstName = subscriber.FirstName,
                    LastName = subscriber.LastName,
                    Email = subscriber.Email,
                    Reference = reference
                },
                cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} for a new subscriber.", customer.Id);
            return customer;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Most likely another application instance created the customer between our lookup and our create
            // (Maxio rejects a second customer with the same reference). If so, use theirs.
            customer = await _client.ReadCustomerByReferenceAsync(reference, cancellationToken);
            if (customer is not null)
            {
                _logger.LogInformation("Maxio customer {CustomerId} was created concurrently; reusing it.", customer.Id);
                return customer;
            }

            throw new SubscriptionRejectedException(exception.Errors, exception);
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(MaxioCustomer customer, MaxioProduct product, IReadOnlyList<MaxioSubscription> existing, CancellationToken cancellationToken)
    {
        var reference = SubscriptionReferenceFor(customer, product, existing);
        var hasHandle = !string.IsNullOrWhiteSpace(product.Handle);
        var request = new MaxioCreateSubscription
        {
            // The spec recommends the handle over the id; the id is only used for a product without a handle.
            ProductHandle = hasHandle ? product.Handle : null,
            ProductId = hasHandle ? null : product.Id,
            CustomerId = customer.Id,
            Reference = reference,
            PaymentCollectionMethod = InvoiceCollectionMethod
        };

        try
        {
            var created = await _client.CreateSubscriptionAsync(request, cancellationToken);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} ({State}) for customer {CustomerId} on product {ProductId}.",
                created.Id, created.State, customer.Id, product.Id);
            return new SubscribeResult(ToSubscription(created), Created: true);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Either a genuine refusal, or the reference is taken because a concurrent request (in another
            // application instance) enrolled the shopper first. The reference tells the two apart.
            var winner = await FindOngoingByReferenceAsync(reference, customer.Id, cancellationToken);
            if (winner is not null)
            {
                _logger.LogInformation("Maxio subscription {SubscriptionId} was created concurrently for customer {CustomerId}; returning it.", winner.Id, customer.Id);
                return new SubscribeResult(ToSubscription(winner), Created: false);
            }

            throw new SubscriptionRejectedException(exception.Errors, exception);
        }
        catch (Exception exception) when (exception is MaxioUnreachableException or MaxioApiException { IsTransient: true })
        {
            // The outcome is unknown: Maxio may have enrolled the shopper before the failure. Read back by
            // reference so that a subscription which does exist is reported instead of an error.
            MaxioSubscription? landed = null;
            try
            {
                landed = await FindOngoingByReferenceAsync(reference, customer.Id, cancellationToken);
            }
            catch (Exception reconciliation) when (reconciliation is MaxioUnreachableException or MaxioApiException or MaxioProtocolException)
            {
                _logger.LogWarning(reconciliation, "Could not verify whether the subscription for Maxio customer {CustomerId} was created; a repeated request will resolve it.", customer.Id);
            }

            if (landed is not null)
            {
                _logger.LogInformation("Maxio subscription {SubscriptionId} was created despite a failed response; returning it.", landed.Id);
                return new SubscribeResult(ToSubscription(landed), Created: true);
            }

            throw;
        }
    }

    private async Task<MaxioSubscription?> FindOngoingByReferenceAsync(string reference, long customerId, CancellationToken cancellationToken)
    {
        var subscription = await _client.FindSubscriptionAsync(reference, cancellationToken);
        return subscription is not null
               && !SubscriptionStates.IsEnded(subscription.State)
               && (subscription.Customer is null || subscription.Customer.Id == customerId)
            ? subscription
            : null;
    }

    private async Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(MaxioSettings settings, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var batch = await _client.ListProductsForProductFamilyAsync(settings.ProductFamilyHandle, page, MaxioClient.MaxPerPage, cancellationToken);
                products.AddRange(batch);
                if (batch.Count < MaxioClient.MaxPerPage)
                {
                    break;
                }
            }
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogError("The configured Maxio product family (Maxio:ProductFamilyHandle) does not exist on the site.");
            throw new BillingConfigurationException("The configured subscription catalog does not exist in the billing system.", exception);
        }

        return products
            .Where(product => product.ArchivedAt is null)
            .Where(product => product.ProductFamily?.Handle is null
                              || string.Equals(product.ProductFamily.Handle, settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ListSubscriptionsAsync(customerId, page, MaxioClient.MaxPerPage, cancellationToken);
            subscriptions.AddRange(batch);
            if (batch.Count < MaxioClient.MaxPerPage)
            {
                break;
            }
        }

        // Fail closed: the result decides what one shopper sees and whether they get enrolled, so a response that
        // was not narrowed to this customer must never be used.
        if (subscriptions.Any(subscription => subscription.Customer is not null && subscription.Customer.Id != customerId))
        {
            throw new MaxioProtocolException("listSubscriptions", "the result contains subscriptions of a different customer.");
        }

        return subscriptions;
    }

    private async Task<string?> GetSiteCurrencyAsync(MaxioSettings settings, CancellationToken cancellationToken)
    {
        // Products carry no currency in the spec; it is a property of the site and effectively immutable.
        var cacheKey = "maxio:site-currency:" + settings.BaseAddress.AbsoluteUri;
        if (_cache.TryGetValue(cacheKey, out string? cached))
        {
            return cached;
        }

        try
        {
            var currency = (await _client.ReadSiteAsync(cancellationToken)).Currency;
            if (!string.IsNullOrWhiteSpace(currency))
            {
                _cache.Set(cacheKey, currency, SiteCurrencyLifetime);
                return currency;
            }
        }
        catch (Exception exception) when (exception is MaxioApiException or MaxioUnreachableException or MaxioProtocolException)
        {
            // The currency is presentation detail; plans are still worth listing without it.
            _logger.LogWarning("Could not read the Maxio site currency ({Reason}); plans are listed without one.", exception.Message);
        }

        return null;
    }

    private MaxioSettings ResolveSettings()
    {
        if (!MaxioSettings.TryCreate(_options.CurrentValue, out var settings, out var problems) || settings is null)
        {
            _logger.LogError("Maxio billing is not configured: {Problems}", problems);
            throw new BillingConfigurationException("Subscription billing is not configured on this server.");
        }

        return settings;
    }

    private static bool Selects(PlanSelector selector, MaxioProduct product) =>
        selector.Id is not null
            ? product.Id == selector.Id
            : string.Equals(product.Handle, selector.Handle, StringComparison.OrdinalIgnoreCase);

    private static bool IsFor(MaxioSubscription subscription, MaxioProduct product) =>
        subscription.Product is { } subscribed
        && (subscribed.Id == product.Id
            || (!string.IsNullOrWhiteSpace(product.Handle) && string.Equals(subscribed.Handle, product.Handle, StringComparison.OrdinalIgnoreCase)));

    private static bool BelongsToFamily(MaxioSubscription subscription, string productFamilyHandle)
    {
        // A customer may hold subscriptions to other product lines of the same Maxio site; those are not ours to show.
        var family = subscription.Product?.ProductFamily?.Handle;
        return family is null || string.Equals(family, productFamilyHandle, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<SubscriptionPlan> ToPlans(IEnumerable<MaxioProduct> products, string? currency) =>
        products
            .Select(product => new SubscriptionPlan
            {
                Id = product.Id,
                Handle = product.Handle,
                Name = product.Name ?? product.Handle ?? product.Id.ToString(CultureInfo.InvariantCulture),
                Description = string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
                PriceInCents = product.PriceInCents ?? 0,
                Currency = currency,
                Interval = product.Interval ?? 1,
                IntervalUnit = product.IntervalUnit ?? "month",
                SetupFeeInCents = product.InitialChargeInCents is > 0 ? product.InitialChargeInCents : null,
                TrialInterval = product.TrialInterval is > 0 ? product.TrialInterval : null,
                TrialIntervalUnit = product.TrialInterval is > 0 ? product.TrialIntervalUnit : null,
                TrialPriceInCents = product.TrialInterval is > 0 ? product.TrialPriceInCents : null,
                PaymentMethodRequired = product.RequireCreditCard ?? false
            })
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(plan => plan.Id)
            .ToList();

    private static Subscription ToSubscription(MaxioSubscription subscription)
    {
        var state = subscription.State ?? "unknown";
        return new Subscription
        {
            Id = subscription.Id,
            State = state,
            PlanId = subscription.Product?.Id,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            // product_price_in_cents is what this subscription is actually billed; the product's list price may
            // have moved on since signup.
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            // next_assessment_at is when payment is next attempted; Maxio keeps the stale value on ended
            // subscriptions, which will never be billed again.
            NextBillingAt = SubscriptionStates.IsEnded(state) ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CanceledAt = subscription.CanceledAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            BalanceInCents = subscription.BalanceInCents
        };
    }

    /// <summary>
    /// Maps provider failures to the provider-neutral <see cref="BillingException"/> family. Returns <c>null</c>
    /// for anything else (including <see cref="BillingException"/>s and cancellation), which then propagates untouched.
    /// </summary>
    private static BillingException? Translate(Exception exception) => exception switch
    {
        MaxioUnreachableException unreachable =>
            new BillingUnavailableException("The billing system could not be reached. Please try again shortly.", unreachable),
        MaxioApiException { IsTransient: true } transient =>
            new BillingUnavailableException("The billing system is temporarily unavailable. Please try again shortly.", transient, transient.RetryAfter),
        MaxioApiException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } denied =>
            new BillingProviderException("The billing system refused this server's credentials.", denied),
        MaxioApiException { StatusCode: HttpStatusCode.UnprocessableEntity } rejected =>
            new SubscriptionRejectedException(rejected.Errors, rejected),
        MaxioApiException unexpected =>
            new BillingProviderException("The billing system returned an unexpected response.", unexpected),
        MaxioProtocolException protocol =>
            new BillingProviderException("The billing system returned an unexpected response.", protocol),
        _ => null
    };
}
