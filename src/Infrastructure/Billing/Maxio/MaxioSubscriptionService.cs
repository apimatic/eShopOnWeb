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
/// Subscriptions with Maxio Advanced Billing as the only system of record; nothing is stored locally.
/// </summary>
/// <remarks>
/// Idempotency rests on Maxio's "reference" values, which are unique per site and which we derive from the user
/// name and the plan. Of any number of concurrent identical requests, on any number of servers, Maxio accepts
/// exactly one create; the others are refused and then read back what the winner created. The same read-back
/// resolves a create whose response was lost.
/// </remarks>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const string CurrencyCacheKey = "maxio-site-currency";
    private const string ReferencePrefix = "eshoponweb";

    // The shop does not capture cards, so subscriptions are invoiced rather than charged automatically.
    private const string PaymentCollectionMethod = "remittance";

    // A canceled subscription keeps its reference, so each re-subscription needs the next number in sequence.
    // Normally the first candidate is free; this only bounds the search when Maxio's data is unexpected.
    private const int MaxReferenceCandidates = 10;

    // While Maxio is still processing a signup, the subscription is visible without its billing dates.
    private const string PendingState = "pending";
    private const int MaxPendingChecks = 8;
    private static readonly TimeSpan _pendingCheckInterval = TimeSpan.FromMilliseconds(500);

    // States a subscription does not come back from by itself. Everything else, including payment
    // problems and states added in future, counts as being subscribed.
    private static readonly HashSet<string> _endedStates = new() { "canceled", "expired", "failed_to_create", "trial_ended" };

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioClient client, IOptions<MaxioOptions> options, IMemoryCache cache, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await ListSubscribableProductsAsync(cancellationToken);
        var currency = await GetSiteCurrencyAsync(cancellationToken);

        return products
            .OrderBy(product => product.PriceInCents)
            .Select(product => new SubscriptionPlan(
                product.Handle!,
                product.Name ?? product.Handle!,
                product.Description,
                ToAmount(product.PriceInCents),
                currency,
                product.Interval,
                product.IntervalUnit ?? string.Empty,
                product.RequireCreditCard))
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        var products = await ListSubscribableProductsAsync(cancellationToken);
        var product = products.FirstOrDefault(candidate => string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (product.RequireCreditCard)
        {
            // Maxio does not enforce this for invoiced subscriptions, so it has to be enforced here.
            throw new SubscriptionRejectedException($"Plan '{product.Handle}' requires a payment method, which this shop cannot collect yet.");
        }

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);

        var previous = (await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken))
            .Where(subscription => IsForPlan(subscription, product))
            .ToList();
        var current = previous.FirstOrDefault(IsCurrent);
        if (current is not null)
        {
            current = await WaitWhilePendingAsync(current, cancellationToken);
            if (current is not null && IsCurrent(current))
            {
                return new SubscribeResult(ToDetails(current), Created: false);
            }
        }

        return await EnrollAsync(subscriber, product, customer, previous.Count + 1, cancellationToken);
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var customer = await _client.FindCustomerAsync(CustomerReference(userName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt)
            .Select(ToDetails)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(subscriber.UserName);
        var existing = await _client.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // Maxio requires both names, but eShopOnWeb accounts only have an email address.
        var request = new MaxioCreateCustomer(subscriber.Email.Split('@')[0], "Customer", subscriber.Email, reference);
        var (customer, created) = await CreateOrReadBackAsync(
            () => _client.CreateCustomerAsync(request, cancellationToken),
            () => _client.FindCustomerAsync(reference, cancellationToken));

        if (created)
        {
            _logger.LogInformation("Created Maxio customer {CustomerId}", customer.Id);
        }

        return customer;
    }

    private async Task<SubscribeResult> EnrollAsync(Subscriber subscriber, MaxioProduct product, MaxioCustomer customer,
        int firstSequence, CancellationToken cancellationToken)
    {
        for (var sequence = firstSequence; sequence < firstSequence + MaxReferenceCandidates; sequence++)
        {
            var reference = $"{CustomerReference(subscriber.UserName)}:{product.Handle}:{sequence}";
            var request = new MaxioCreateSubscription(product.Handle!, customer.Id, reference, PaymentCollectionMethod);
            var (subscription, created) = await CreateOrReadBackAsync(
                () => _client.CreateSubscriptionAsync(request, cancellationToken),
                () => _client.FindSubscriptionAsync(reference, cancellationToken));

            if (created)
            {
                _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {PlanHandle} for customer {CustomerId}",
                    subscription.Id, product.Handle, customer.Id);
                return new SubscribeResult(ToDetails(subscription), Created: true);
            }

            var existing = await WaitWhilePendingAsync(subscription, cancellationToken);
            if (existing is not null && IsCurrent(existing) && IsForPlan(existing, product))
            {
                return new SubscribeResult(ToDetails(existing), Created: false);
            }

            // The reference belongs to a subscription that has ended, failed or was moved to another plan; try the next one.
        }

        throw new BillingUnavailableException($"No free subscription reference found for Maxio customer {customer.Id}.");
    }

    /// <summary>
    /// Gives a concurrent signup a few seconds to finish, so that every caller gets to see its outcome.
    /// Returns null when the subscription no longer exists because that signup failed.
    /// </summary>
    private async Task<MaxioSubscription?> WaitWhilePendingAsync(MaxioSubscription subscription, CancellationToken cancellationToken)
    {
        MaxioSubscription? latest = subscription;
        for (var check = 0; latest?.State == PendingState && check < MaxPendingChecks; check++)
        {
            await Task.Delay(_pendingCheckInterval, cancellationToken);
            latest = await _client.ReadSubscriptionAsync(subscription.Id, cancellationToken);
        }

        return latest;
    }

    /// <summary>
    /// Creates a record that has a unique reference. If that is refused or its outcome is unknown, looks the
    /// reference up to find out whether the record exists after all, and only fails when it does not.
    /// </summary>
    private static async Task<(T Record, bool Created)> CreateOrReadBackAsync<T>(Func<Task<T>> create, Func<Task<T?>> find) where T : class
    {
        try
        {
            return (await create(), true);
        }
        catch (MaxioValidationException ex)
        {
            var existing = await find();
            return existing is not null ? (existing, false) : throw new SubscriptionRejectedException(ex.Message);
        }
        catch (BillingUnavailableException)
        {
            var existing = await find();
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task<IReadOnlyList<MaxioProduct>> ListSubscribableProductsAsync(CancellationToken cancellationToken)
    {
        var products = await _client.ListProductsAsync(_options.ProductFamilyHandle, cancellationToken);
        return products.Where(product => !string.IsNullOrEmpty(product.Handle) && product.ArchivedAt is null).ToList();
    }

    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CurrencyCacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            currency = (await _client.ReadSiteAsync(cancellationToken)).Currency;
            return _cache.Set(CurrencyCacheKey, currency, TimeSpan.FromHours(1));
        }
        catch (Exception ex) when (ex is BillingUnavailableException or MaxioValidationException)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site currency; listing plans without it");
            return null;
        }
    }

    // User names are unique ignoring case in ASP.NET Core Identity, and cannot contain a colon by default.
    private static string CustomerReference(string userName) => $"{ReferencePrefix}:{userName.ToLowerInvariant()}";

    private static bool IsCurrent(MaxioSubscription subscription) => !_endedStates.Contains(subscription.State ?? string.Empty);

    private static bool IsForPlan(MaxioSubscription subscription, MaxioProduct product) =>
        string.Equals(subscription.Product?.Handle, product.Handle, StringComparison.OrdinalIgnoreCase);

    private static decimal ToAmount(long cents) => cents / 100m;

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription)
    {
        var cancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false;

        // Maxio keeps reporting the old assessment date for subscriptions that will not be billed again.
        var willBeBilled = IsCurrent(subscription) && subscription.State != "on_hold" && !cancelAtEndOfPeriod;

        return new SubscriptionDetails(
            subscription.Id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            subscription.State ?? "unknown",
            willBeBilled ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null,
            cancelAtEndOfPeriod,
            subscription.CreatedAt,
            subscription.CanceledAt);
    }
}
