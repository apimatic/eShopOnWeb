using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
/// Subscription billing backed by Maxio, which is the only store: nothing is persisted locally.
/// </summary>
/// <remarks>
/// Idempotency rests on Maxio enforcing unique references. The customer reference is derived from the user name, and
/// the subscription reference from customer, plan and a sequence number, so racing requests - from a double-click,
/// another server instance or a retry after a restart - all compete for the same reference and only one can win.
/// Maxio's uniqueness_token is deliberately not used: a token stays burned for 60 minutes even if the request was
/// refused, which would block a legitimate retry.
/// </remarks>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const string CUSTOMER_REFERENCE_PREFIX = "eshoponweb:";
    private const string SITE_CACHE_KEY = "maxio-site";
    private const int MAX_CREATE_ATTEMPTS = 2;

    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromMinutes(10);

    // How long to wait for a write with an unknown outcome to become visible.
    private static readonly TimeSpan[] _reconcileDelays =
    {
        TimeSpan.Zero, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(2)
    };

    // Every other state is, or can become, billable again, so a second subscription would double-charge the shopper.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    private readonly MaxioApiClient _client;
    private readonly IOptions<MaxioOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    // Queues a shopper's double-clicks within this instance, so that Maxio's uniqueness check is only the backstop.
    // Striped by hash to keep the number of locks bounded.
    private readonly SemaphoreSlim[] _shopperLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();

    public MaxioSubscriptionBillingService(MaxioApiClient client, IOptions<MaxioOptions> options, IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync<IReadOnlyList<SubscriptionPlan>>(async () =>
        {
            var products = await ListSubscribableProductsAsync(cancellationToken);
            var site = await GetSiteAsync(cancellationToken);

            return products
                .OrderBy(p => p.PriceInCents)
                .ThenBy(p => p.Handle, StringComparer.Ordinal)
                .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, ToAmount(p.PriceInCents), site.Currency,
                    p.Interval, p.IntervalUnit ?? "month", p.RequireCreditCard == true))
                .ToList();
        });

    public Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken cancellationToken = default) =>
        ExecuteAsync(async () =>
        {
            var products = await ListSubscribableProductsAsync(cancellationToken);
            var product = products.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingException(BillingError.PlanNotFound, "The requested subscription plan does not exist.");

            // Must be enforced here: Maxio accepts such a signup when it is billed by invoice, as ours are.
            if (product.RequireCreditCard == true)
            {
                throw new BillingException(BillingError.PaymentMethodRequired,
                    "This plan requires a stored payment method, which is not supported yet. Please choose another plan.");
            }

            var customerReference = GetCustomerReference(shopper);
            var shopperLock = _shopperLocks[(uint)customerReference.GetHashCode() % _shopperLocks.Length];
            await shopperLock.WaitAsync(cancellationToken);
            try
            {
                var customer = await EnsureCustomerAsync(shopper, customerReference, cancellationToken);
                var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

                var current = subscriptions.FirstOrDefault(s => IsFor(product, s) && !HasEnded(s));
                return current is not null
                    ? new SubscribeResult(ToShopperSubscription(current), Created: false)
                    : await CreateSubscriptionAsync(customer, customerReference, product, subscriptions, cancellationToken);
            }
            finally
            {
                shopperLock.Release();
            }
        });

    public Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(Shopper shopper, CancellationToken cancellationToken = default) =>
        ExecuteAsync<IReadOnlyList<ShopperSubscription>>(async () =>
        {
            var customer = await _client.FindCustomerAsync(GetCustomerReference(shopper), cancellationToken);
            if (customer is null)
            {
                return Array.Empty<ShopperSubscription>();
            }

            var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            return subscriptions
                .OrderByDescending(s => s.CreatedAt)
                .Select(ToShopperSubscription)
                .ToList();
        });

    private async Task<MaxioCustomer> EnsureCustomerAsync(Shopper shopper, string reference, CancellationToken cancellationToken)
    {
        var existing = await _client.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // Maxio requires both names, but eShopOnWeb accounts only have an e-mail address.
        var newCustomer = new MaxioNewCustomer(shopper.Email.Split('@')[0], "(eShopOnWeb)", shopper.Email, reference);
        var (customer, created) = await CreateOnceAsync(
            () => _client.CreateCustomerAsync(newCustomer, cancellationToken),
            () => _client.FindCustomerAsync(reference, cancellationToken),
            cancellationToken);

        if (created)
        {
            _logger.LogInformation("Created Maxio customer {CustomerId}", customer.Id);
        }
        return customer;
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(MaxioCustomer customer, string customerReference, MaxioProduct product,
        IReadOnlyList<MaxioSubscription> existing, CancellationToken cancellationToken)
    {
        // Ended subscriptions keep their reference, so a returning subscriber moves on to the next free number.
        var usedReferences = existing.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reference = Enumerable.Range(1, int.MaxValue)
            .Select(n => $"{customerReference}:{product.Handle}:{n}")
            .First(r => !usedReferences.Contains(r));

        // No card is collected, so bill by invoice; automatic collection would refuse the signup for lack of a payment
        // method. The name of that collection method depends on the site's invoicing architecture.
        var site = await GetSiteAsync(cancellationToken);
        var newSubscription = new MaxioNewSubscription(product.Handle!, customer.Id, reference,
            site.RelationshipInvoicingEnabled ? "remittance" : "invoice");

        var (subscription, created) = await CreateOnceAsync(
            () => _client.CreateSubscriptionAsync(newSubscription, cancellationToken),
            () => _client.FindSubscriptionAsync(reference, cancellationToken),
            cancellationToken);

        if (created)
        {
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {PlanHandle} for customer {CustomerId}",
                subscription.Id, product.Handle, customer.Id);
        }
        return new SubscribeResult(ToShopperSubscription(subscription), created);
    }

    /// <summary>
    /// Creates a record that has a unique reference. If the outcome is unknown or someone else got there first, looks the
    /// record up instead of failing. Trying again is safe because Maxio refuses a second record with the same reference.
    /// </summary>
    private static async Task<(T Record, bool Created)> CreateOnceAsync<T>(Func<Task<T>> create, Func<Task<T?>> find,
        CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return (await create(), true);
            }
            catch (MaxioApiException ex) when (ex.IsTransient || ex.IsReferenceTaken)
            {
                foreach (var delay in _reconcileDelays)
                {
                    await Task.Delay(delay, cancellationToken);
                    if (await find() is { } record)
                    {
                        // A taken reference on the first try means that another request created the record.
                        return (record, Created: !(ex.IsReferenceTaken && attempt == 1));
                    }
                }

                if (attempt == MAX_CREATE_ATTEMPTS)
                {
                    throw new MaxioApiException(null, new[] { "The outcome of the request could not be determined." }, ex);
                }
            }
        }
    }

    private async Task<IReadOnlyList<MaxioProduct>> ListSubscribableProductsAsync(CancellationToken cancellationToken)
    {
        var products = await _client.ListProductsAsync(_options.Value.ProductFamilyHandle!, cancellationToken);

        // Handles are optional in Maxio, but they are the only stable way to refer to a plan.
        return products.Where(p => !string.IsNullOrEmpty(p.Handle)).ToList();
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) =>
        (await _cache.GetOrCreateAsync(SITE_CACHE_KEY, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = _siteCacheDuration;
            return _client.GetSiteAsync(cancellationToken);
        }))!;

    /// <summary>Translates provider and configuration failures into errors that are safe to show to a shopper.</summary>
    private async Task<T> ExecuteAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation();
        }
        catch (OptionsValidationException ex)
        {
            _logger.LogError("Subscription billing is not configured: {Failures}", ex.Message);
            throw new BillingException(BillingError.Unavailable, "Subscription billing is not available.", ex);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            throw new BillingException(BillingError.Rejected, "The billing system did not accept the request.", ex);
        }
        catch (MaxioApiException ex)
        {
            if (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                _logger.LogError(ex, "Maxio refused the configured credentials or product family; check the {Section} settings",
                    MaxioOptions.SECTION_NAME);
            }
            throw new BillingException(BillingError.Unavailable, "Subscription billing is temporarily unavailable. Please try again later.", ex);
        }
    }

    // User names are unique regardless of case, but tokens carry them as typed at sign-in.
    private static string GetCustomerReference(Shopper shopper) =>
        CUSTOMER_REFERENCE_PREFIX + shopper.UserName.Trim().ToLowerInvariant();

    private static bool IsFor(MaxioProduct product, MaxioSubscription subscription) =>
        subscription.Product is { } subscribed
        && (subscribed.Id == product.Id || string.Equals(subscribed.Handle, product.Handle, StringComparison.OrdinalIgnoreCase));

    private static bool HasEnded(MaxioSubscription subscription) =>
        subscription.State is not null && _endedStates.Contains(subscription.State);

    private static ShopperSubscription ToShopperSubscription(MaxioSubscription subscription)
    {
        var product = subscription.Product;

        // The next assessment normally equals the period end, but moves when a failed payment is due to be retried.
        var nextBillingDate = HasEnded(subscription) ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;

        return new ShopperSubscription(
            subscription.Id,
            product?.Handle,
            product?.Name,
            // What this subscriber pays, which can differ from the plan's current price.
            ToAmount(subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0),
            subscription.Currency ?? string.Empty,
            product?.Interval,
            product?.IntervalUnit,
            subscription.State ?? "unknown",
            nextBillingDate?.ToUniversalTime(),
            subscription.CancelAtEndOfPeriod == true,
            subscription.CreatedAt?.ToUniversalTime());
    }

    private static decimal ToAmount(long cents) => cents / 100m;
}
