using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Subscription billing with Maxio as the only store: nothing is persisted locally. Shoppers and their subscriptions are
/// found again through "reference" values derived from the user name, which Maxio enforces to be unique. That uniqueness,
/// not a local lock or table, is what makes subscribing idempotent across restarts and app instances.
/// </summary>
internal class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const string REFERENCE_PREFIX = "eshopweb";

    // Invoice the shopper. "automatic" would require a payment method on file, which this app does not capture.
    private const string COLLECTION_METHOD = "remittance";

    private const string PENDING_STATE = "pending";

    private const string CURRENCY_CACHE_KEY = "maxio-site-currency";

    // The states a subscription does not come back from by itself. Others that the spec files under "End of Life"
    // (on_hold, suspended) can resume, so a second subscription next to those would lead to double billing.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    // Spares Maxio most of the conflicting writes of a double-click. Striped, so that it does not grow with the user base.
    private static readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(MaxioClient client,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var currencyTask = GetCurrencyAsync(cancellationToken);
        var products = await _client.ListProductsAsync(_options.ProductFamilyHandle!, cancellationToken);
        var currency = await currencyTask;

        var plans = new List<SubscriptionPlan>();
        foreach (var product in products)
        {
            if (string.IsNullOrEmpty(product.Handle))
            {
                _logger.LogWarning("Maxio product {ProductId} is not offered as a plan because it has no handle", product.Id);
                continue;
            }

            plans.Add(new SubscriptionPlan
            {
                Handle = product.Handle,
                Name = product.Name ?? product.Handle,
                Description = product.Description,
                PriceInCents = product.PriceInCents,
                Currency = currency,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit,
                RequiresPaymentMethod = product.RequireCreditCard
            });
        }

        return plans;
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle)
    {
        var products = await _client.ListProductsAsync(_options.ProductFamilyHandle!, CancellationToken.None);
        var product = products.FirstOrDefault(p => IsHandle(p, planHandle)) ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (product.RequireCreditCard)
        {
            throw new BillingRejectedException($"Plan '{product.Handle}' requires a payment method on file, which is not supported.");
        }

        var customerReference = GetCustomerReference(subscriber);
        var subscribeLock = _locks[(uint)customerReference.GetHashCode() % _locks.Length];

        await subscribeLock.WaitAsync();
        try
        {
            var customer = await GetOrCreateCustomerAsync(subscriber, customerReference);
            return await GetOrCreateSubscriptionAsync(customer, product.Handle!);
        }
        finally
        {
            subscribeLock.Release();
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customer = await _client.FindCustomerAsync(GetCustomerReference(subscriber), cancellationToken);
        if (customer == null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _client.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).Select(Map).ToList();
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(Subscriber subscriber, string reference)
    {
        var customer = await _client.FindCustomerAsync(reference, CancellationToken.None);
        if (customer != null)
        {
            return customer;
        }

        try
        {
            // Maxio requires a name, but eShopOnWeb does not know its users by one.
            customer = await _client.CreateCustomerAsync(new CreateCustomer(
                FirstName: subscriber.Email.Split('@')[0],
                LastName: "Shopper",
                Email: subscriber.Email,
                Reference: reference));

            _logger.LogInformation("Created Maxio customer {CustomerId}", customer.Id);
            return customer;
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Either a concurrent request created the customer first, or this one did and the response got lost.
            customer = await _client.FindCustomerAsync(reference, CancellationToken.None);
            if (customer == null)
            {
                throw;
            }

            _logger.LogInformation("Reusing Maxio customer {CustomerId} after a failed attempt to create it: {Reason}", customer.Id, ex.Message);
            return customer;
        }
    }

    private async Task<SubscribeResult> GetOrCreateSubscriptionAsync(MaxioCustomer customer, string planHandle)
    {
        var planSubscriptions = (await _client.ListSubscriptionsAsync(customer.Id, CancellationToken.None))
            .Where(s => s.Product != null && IsHandle(s.Product, planHandle))
            .ToList();

        var current = planSubscriptions.FirstOrDefault(s => !HasEnded(s));
        if (current != null)
        {
            return new SubscribeResult(Map(await WaitUntilCreatedAsync(current)), Created: false);
        }

        // Concurrent requests see the same history and so arrive at the same reference, of which Maxio accepts only one.
        // An ended subscription keeps its reference, hence the part that changes once the shopper may subscribe again.
        var lastEndedId = planSubscriptions.Select(s => s.Id).DefaultIfEmpty(0).Max();
        var reference = $"{REFERENCE_PREFIX}:{customer.Id}:{planHandle}:{lastEndedId}";

        try
        {
            var created = await _client.CreateSubscriptionAsync(new CreateSubscription(planHandle, customer.Id, reference, COLLECTION_METHOD));

            _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {PlanHandle} for customer {CustomerId}", created.Id, planHandle, customer.Id);
            return new SubscribeResult(Map(created), Created: true);
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // As with customers: a concurrent request won, or the response got lost.
            var existing = await _client.FindSubscriptionAsync(reference, CancellationToken.None);
            if (existing == null || HasEnded(existing))
            {
                throw;
            }

            _logger.LogInformation("Reusing Maxio subscription {SubscriptionId} after a failed attempt to create it: {Reason}", existing.Id, ex.Message);
            return new SubscribeResult(Map(await WaitUntilCreatedAsync(existing)), Created: false);
        }
    }

    /// <summary>
    /// While another request is still creating the subscription, Maxio shows it in the transient "pending" state and
    /// without a billing date. Gives it a moment, so that the shopper gets to see the outcome.
    /// </summary>
    private async Task<MaxioSubscription> WaitUntilCreatedAsync(MaxioSubscription subscription)
    {
        for (var attempt = 0; attempt < 5 && subscription.State == PENDING_STATE && subscription.Reference != null; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            subscription = await _client.FindSubscriptionAsync(subscription.Reference, CancellationToken.None)
                ?? throw new BillingUnavailableException($"Maxio subscription {subscription.Id} disappeared while it was being created.");
        }

        return subscription;
    }

    /// <summary>
    /// Products carry no currency of their own; their prices are in the site's currency.
    /// </summary>
    private async Task<string?> GetCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CURRENCY_CACHE_KEY, out string? currency))
        {
            return currency;
        }

        try
        {
            currency = (await _client.ReadSiteAsync(cancellationToken))?.Currency;
        }
        catch (BillingUnavailableException ex)
        {
            _logger.LogWarning(ex, "Listing plans without a currency");
        }

        if (currency != null)
        {
            _cache.Set(CURRENCY_CACHE_KEY, currency, TimeSpan.FromHours(1));
        }

        return currency;
    }

    // User names are case-insensitive, and the token carries whatever casing the shopper logged in with.
    private static string GetCustomerReference(Subscriber subscriber) => $"{REFERENCE_PREFIX}:{subscriber.UserName.ToLowerInvariant()}";

    private static bool IsHandle(MaxioProduct product, string handle) => string.Equals(product.Handle, handle, StringComparison.OrdinalIgnoreCase);

    private static bool HasEnded(MaxioSubscription subscription) => subscription.State != null && _endedStates.Contains(subscription.State);

    private static CustomerSubscription Map(MaxioSubscription subscription)
    {
        // Maxio keeps reporting an assessment date on subscriptions that will not be billed anymore.
        var willBeBilled = !HasEnded(subscription) && subscription.CancelAtEndOfPeriod != true;

        return new CustomerSubscription
        {
            Id = subscription.Id,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            State = subscription.State ?? "unknown",
            NextBillingDate = willBeBilled ? (subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt)?.ToUniversalTime() : null,
            CreatedAt = subscription.CreatedAt?.ToUniversalTime()
        };
    }
}
