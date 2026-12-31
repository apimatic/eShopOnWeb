using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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
/// Subscription billing with Maxio as the only store. Nothing is persisted locally: Maxio customers and subscriptions
/// carry a <c>reference</c> derived from the shopper, which Maxio requires to be unique. That makes subscribing
/// idempotent across restarts, lost responses and multiple app instances.
/// </summary>
internal class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const string SiteCacheKey = "Maxio:Site";
    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromHours(1);
    private static readonly TimeSpan _createRetryDelay = TimeSpan.FromMilliseconds(500);

    // States from which a subscription does not come back by itself, so subscribing again means a new one.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    private readonly MaxioClient _client;
    private readonly IOptions<MaxioOptions> _options;
    private readonly SubscriberLock _subscriberLock;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(MaxioClient client, IOptions<MaxioOptions> options, SubscriberLock subscriberLock,
        IMemoryCache cache, ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _options = options;
        _subscriberLock = subscriberLock;
        _cache = cache;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        TranslateFailuresAsync<IReadOnlyList<SubscriptionPlan>>(async () =>
        {
            var products = await ListSubscribableProductsAsync(cancellationToken);
            var currency = (await TryReadSiteAsync(cancellationToken))?.Currency;

            return products
                .Select(product => new SubscriptionPlan(
                    product.Handle!,
                    product.Name ?? product.Handle!,
                    string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
                    FromCents(product.PriceInCents),
                    currency,
                    product.Interval,
                    product.IntervalUnit ?? string.Empty,
                    product.RequireCreditCard == true))
                .OrderBy(plan => plan.Price)
                .ThenBy(plan => plan.Name, StringComparer.Ordinal)
                .ToList();
        });

    public Task<IReadOnlyList<UserSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default) =>
        TranslateFailuresAsync<IReadOnlyList<UserSubscription>>(async () =>
        {
            var customer = await _client.FindCustomerAsync(CustomerReference(userName), cancellationToken);
            if (customer is null)
            {
                return Array.Empty<UserSubscription>();
            }

            var subscriptions = await _client.ListSubscriptionsAsync(customer.Id, cancellationToken);
            return subscriptions
                .OrderByDescending(subscription => subscription.CreatedAt)
                .ThenByDescending(subscription => subscription.Id)
                .Select(ToUserSubscription)
                .ToList();
        });

    public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default) =>
        TranslateFailuresAsync(async () =>
        {
            // Resolving the plan through the configured family stops callers subscribing to unrelated products on the site.
            var product = (await ListSubscribableProductsAsync(cancellationToken)).FirstOrDefault(p => p.Handle == planHandle)
                ?? throw new SubscriptionPlanNotFoundException(planHandle);

            // Maxio does not enforce this for remittance subscriptions, so it has to be checked here.
            if (product.RequireCreditCard == true)
            {
                throw new SubscriptionRejectedException($"Plan '{planHandle}' requires a payment method, which is not supported here.");
            }

            var customerReference = CustomerReference(subscriber.UserName);
            using var _ = await _subscriberLock.AcquireAsync(customerReference, cancellationToken);

            var customer = await EnsureCustomerAsync(subscriber, customerReference, cancellationToken);

            var planSubscriptions = (await _client.ListSubscriptionsAsync(customer.Id, cancellationToken))
                .Where(subscription => subscription.Product?.Handle == planHandle)
                .ToList();

            var current = planSubscriptions.FirstOrDefault(subscription => !HasEnded(subscription));
            if (current is not null)
            {
                return new SubscribeResult(ToUserSubscription(current), Created: false);
            }

            // Concurrent requests see the same history and so compete for the same reference, which only one can get.
            // Including the last ended subscription frees up a new reference for someone who cancelled and came back.
            var lastEndedId = planSubscriptions.Select(subscription => subscription.Id).DefaultIfEmpty(0).Max();
            var reference = SubscriptionReference(customerReference, planHandle, lastEndedId);

            var request = new CreateSubscription(planHandle, customer.Id, reference, await GetCollectionMethodAsync(cancellationToken));
            var (subscription, created) = await CreateOrFindAsync(
                token => _client.CreateSubscriptionAsync(request, token, cancellationToken),
                () => _client.FindSubscriptionAsync(reference, cancellationToken),
                cancellationToken);

            _logger.LogInformation("Maxio subscription {SubscriptionId} on plan {PlanHandle} {Outcome} for customer {CustomerId}",
                subscription.Id, planHandle, created ? "created" : "found", customer.Id);

            return new SubscribeResult(ToUserSubscription(subscription), created);
        });

    private async Task<IReadOnlyList<MaxioProduct>> ListSubscribableProductsAsync(CancellationToken cancellationToken)
    {
        var products = await _client.ListProductsAsync(_options.Value.ProductFamilyHandle, cancellationToken);
        return products.Where(product => product.ArchivedAt is null && !string.IsNullOrEmpty(product.Handle)).ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(Subscriber subscriber, string reference, CancellationToken cancellationToken)
    {
        var existing = await _client.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // Maxio requires a name, which eShopOnWeb does not collect.
        var request = new CreateCustomer(subscriber.Email.Split('@')[0], "(eShopOnWeb)", subscriber.Email, reference);
        var (customer, _) = await CreateOrFindAsync(
            token => _client.CreateCustomerAsync(request, token, cancellationToken),
            () => _client.FindCustomerAsync(reference, cancellationToken),
            cancellationToken);
        return customer;
    }

    /// <summary>
    /// Creates a resource that has a unique reference. A failed create may still have taken effect, so it is always
    /// reconciled by reference first, and repeated at most once under the same uniqueness token.
    /// </summary>
    private async Task<(T Resource, bool Created)> CreateOrFindAsync<T>(Func<string, Task<T>> createAsync, Func<Task<T?>> findAsync,
        CancellationToken cancellationToken) where T : class
    {
        var uniquenessToken = Guid.NewGuid().ToString();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return (await createAsync(uniquenessToken), true);
            }
            catch (MaxioApiException ex) when (ex.MayAlreadyExist)
            {
                _logger.LogWarning("{Reason}. Checking whether it exists anyway.", ex.Message);

                var found = await findAsync();
                if (found is not null)
                {
                    return (found, false);
                }

                if (ex.IsRejection)
                {
                    throw new SubscriptionRejectedException(
                        $"The subscription was declined: {(ex.Errors.Count > 0 ? string.Join(" ", ex.Errors) : "no reason was given.")}", ex);
                }

                if (attempt == 2)
                {
                    throw;
                }

                await Task.Delay(_createRetryDelay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// No card is captured in this flow, so charges must be invoiced: Maxio refuses signups whose collection is automatic
    /// when there is no payment method on file. The name of that method depends on the site's invoicing architecture.
    /// </summary>
    private async Task<string> GetCollectionMethodAsync(CancellationToken cancellationToken) =>
        (await TryReadSiteAsync(cancellationToken))?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";

    /// <summary>Site settings only refine the result, so failing to read them does not fail the request.</summary>
    private async Task<MaxioSite?> TryReadSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out MaxioSite? cached))
        {
            return cached;
        }

        try
        {
            return _cache.Set(SiteCacheKey, await _client.ReadSiteAsync(cancellationToken), _siteCacheDuration);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning(ex, "Could not read Maxio site settings; continuing with defaults.");
            return null;
        }
    }

    private async Task<T> TranslateFailuresAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is MaxioApiException or OptionsValidationException)
        {
            _logger.LogError(ex, "Subscription billing request failed.");
            throw new BillingUnavailableException(ex);
        }
    }

    private static UserSubscription ToUserSubscription(MaxioSubscription subscription) => new(
        subscription.Id,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit,
        subscription.State,
        HasEnded(subscription) || subscription.CancelAtEndOfPeriod == true
            ? null
            : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        subscription.CreatedAt);

    private static bool HasEnded(MaxioSubscription subscription) => _endedStates.Contains(subscription.State);

    private static decimal FromCents(long cents) => cents / 100m;

    // Hashing gives references a fixed length and keeps e-mail addresses out of URLs and logs. User names are
    // case-insensitive in ASP.NET Core Identity, but the token carries whatever casing was typed at sign-in.
    private static string CustomerReference(string userName) => $"eshopweb-{Hash(userName.ToUpperInvariant())}";

    private static string SubscriptionReference(string customerReference, string planHandle, long lastEndedId) =>
        $"eshopweb-sub-{Hash($"{customerReference}|{planHandle}|{lastEndedId}")}";

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();
}
