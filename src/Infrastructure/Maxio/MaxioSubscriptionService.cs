using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscription billing backed by Maxio.
/// <para>
/// Idempotency rests on Maxio enforcing unique customer and subscription "reference" values. References are derived
/// from the user name and plan, so repeated or concurrent requests, on any number of instances, contend for the same
/// reference: one create wins and the others pick up its result.
/// </para>
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    // Collects by invoice, so no stored payment method is needed. With the site default of "automatic", Maxio refuses
    // to start a priced plan without a card on file.
    private const string RemittanceCollection = "remittance";

    private const string PendingState = "pending";

    private const string CurrencyCacheKey = "maxio-site-currency";
    private static readonly TimeSpan _currencyCacheDuration = TimeSpan.FromHours(1);

    // How long to wait for a competing or interrupted create to become visible.
    private static readonly TimeSpan[] _reconcileDelays =
    {
        TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)
    };

    // End-of-life states from Subscription-State.yaml after which a shopper may subscribe again. "on_hold" and
    // "suspended" are left out because those subscriptions can resume billing.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    private readonly IMaxioClient _maxio;
    private readonly ISubscriberDirectory _subscribers;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(IMaxioClient maxio, ISubscriberDirectory subscribers, IMemoryCache cache,
        ILogger<MaxioSubscriptionService> logger)
    {
        _maxio = maxio;
        _subscribers = subscribers;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var products = await ListSubscribableProductsAsync(cancellationToken);
            var currency = await GetSiteCurrencyAsync(cancellationToken);

            return products.OrderBy(product => product.PriceInCents).Select(product => ToPlan(product, currency)).ToList();
        }
        catch (MaxioApiException ex)
        {
            throw Translate(ex);
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);

        try
        {
            var products = await ListSubscribableProductsAsync(cancellationToken);
            var product = products.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
                ?? throw new SubscriptionPlanNotFoundException(planHandle);

            var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
            var existing = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

            var current = existing.FirstOrDefault(subscription => IsCurrentSubscriptionTo(product, subscription));
            if (current is not null)
            {
                current = await WaitUntilCreatedAsync(current, cancellationToken);
                return new SubscribeResult(ToSubscription(current), Created: false);
            }

            if (product.RequireCreditCard)
            {
                throw new BillingRejectedException($"The plan '{product.Name}' requires a payment method, which cannot be provided here.");
            }

            return await CreateSubscriptionAsync(subscriber, customer, product, existing, cancellationToken);
        }
        catch (MaxioApiException ex)
        {
            throw Translate(ex);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);

        try
        {
            var customer = await _maxio.ReadCustomerByReferenceAsync(CustomerReference(subscriber), cancellationToken);
            if (customer is null) return Array.Empty<CustomerSubscription>();

            var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            return subscriptions
                .OrderBy(HasEnded)
                .ThenByDescending(subscription => subscription.CreatedAt)
                .Select(ToSubscription)
                .ToList();
        }
        catch (MaxioApiException ex)
        {
            throw Translate(ex);
        }
    }

    private async Task<Subscriber> GetSubscriberAsync(string userName) =>
        await _subscribers.FindAsync(userName) ?? throw new SubscriberNotFoundException();

    private async Task<IReadOnlyList<MaxioProduct>> ListSubscribableProductsAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsForProductFamilyAsync(cancellationToken);
        return products.Where(product => product.ArchivedAt is null && !string.IsNullOrEmpty(product.Handle)).ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(subscriber);

        var customer = await _maxio.ReadCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null) return customer;

        var (firstName, lastName) = DeriveName(subscriber);
        try
        {
            customer = await _maxio.CreateCustomerAsync(new MaxioCreateCustomer(firstName, lastName, subscriber.Email, reference), cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId}", customer.Id);
            return customer;
        }
        catch (MaxioApiException ex) when (ex.IsRejection || ex.IsOutcomeUnknown)
        {
            return await ReconcileAsync(ex, () => _maxio.ReadCustomerByReferenceAsync(reference, cancellationToken), cancellationToken);
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(Subscriber subscriber, MaxioCustomer customer, MaxioProduct product,
        IReadOnlyList<MaxioSubscription> existing, CancellationToken cancellationToken)
    {
        var reference = NextSubscriptionReference(subscriber, product, existing);

        try
        {
            var created = await _maxio.CreateSubscriptionAsync(
                new MaxioCreateSubscription(product.Handle!, customer.Id, reference, RemittanceCollection), cancellationToken);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {PlanHandle} for customer {CustomerId}",
                created.Id, product.Handle, customer.Id);
            return new SubscribeResult(ToSubscription(created), Created: true);
        }
        catch (MaxioApiException ex) when (ex.IsRejection || ex.IsOutcomeUnknown)
        {
            var winner = await ReconcileAsync(ex, async () =>
            {
                var found = await _maxio.FindSubscriptionAsync(reference, cancellationToken);
                return found is not null && IsCurrentSubscriptionTo(product, found) ? found : null;
            }, cancellationToken);
            winner = await WaitUntilCreatedAsync(winner, cancellationToken);
            return new SubscribeResult(ToSubscription(winner), Created: false);
        }
    }

    /// <summary>
    /// A subscription that a competing request is still creating is visible as "pending", without billing dates, and
    /// can yet disappear if its signup fails. Waits for the outcome so that the caller gets a real confirmation.
    /// </summary>
    private async Task<MaxioSubscription> WaitUntilCreatedAsync(MaxioSubscription subscription, CancellationToken cancellationToken)
    {
        foreach (var delay in _reconcileDelays)
        {
            if (subscription.State != PendingState || subscription.Reference is null) break;
            await Task.Delay(delay, cancellationToken);
            subscription = await _maxio.FindSubscriptionAsync(subscription.Reference, cancellationToken)
                ?? throw new BillingUnavailableException();
        }

        return subscription;
    }

    /// <summary>
    /// After a failed create, looks for the record under the reference we tried to use: a concurrent request may have
    /// taken it, or our own request may have succeeded without us seeing the response.
    /// </summary>
    private async Task<T> ReconcileAsync<T>(MaxioApiException failure, Func<Task<T?>> find, CancellationToken cancellationToken)
        where T : class
    {
        var found = await find();

        // Maxio reports a taken reference, or fails outright, while the competing create is still in progress. Other
        // rejections are final, so there is nothing to wait for.
        var isReferenceTaken = failure.Errors.Any(error => error.StartsWith("Reference", StringComparison.OrdinalIgnoreCase));
        if (failure.IsOutcomeUnknown || isReferenceTaken)
        {
            foreach (var delay in _reconcileDelays)
            {
                if (found is not null) break;
                await Task.Delay(delay, cancellationToken);
                found = await find();
            }
        }

        if (found is not null)
        {
            _logger.LogInformation("Resolved a failed Maxio create to the existing record");
            return found;
        }

        // The competing create did not go through, so the reference error means nothing to the caller; a retry can succeed.
        if (isReferenceTaken) throw new BillingUnavailableException(failure);

        throw failure;
    }

    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CurrencyCacheKey, out string? currency)) return currency;

        try
        {
            currency = (await _maxio.ReadSiteAsync(cancellationToken)).Currency;
        }
        catch (MaxioApiException)
        {
            // Already logged by the client. Plans are still useful without the currency code.
            return null;
        }

        return _cache.Set(CurrencyCacheKey, currency, _currencyCacheDuration);
    }

    // The user name is what identifies a buyer throughout this application (see Basket and Order), and unlike the
    // identity store's generated ids it survives a restart of the in-memory database.
    private static string CustomerReference(Subscriber subscriber) => $"eshoponweb:{subscriber.UserName.ToLowerInvariant()}";

    /// <summary>
    /// The first unused reference for this user and plan. Ended subscriptions keep their reference in Maxio, so
    /// subscribing again after a cancellation moves on to the next number.
    /// </summary>
    private static string NextSubscriptionReference(Subscriber subscriber, MaxioProduct product, IReadOnlyList<MaxioSubscription> existing)
    {
        var used = existing.Select(subscription => subscription.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var number = 1;
        string reference;
        do
        {
            reference = string.Create(CultureInfo.InvariantCulture, $"{CustomerReference(subscriber)}:{product.Handle}:{number++}");
        } while (used.Contains(reference));

        return reference;
    }

    /// <summary>Maxio requires a first and last name, which eShopOnWeb accounts do not have.</summary>
    private static (string FirstName, string LastName) DeriveName(Subscriber subscriber)
    {
        var parts = subscriber.Email.Split('@')[0].Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => ("eShopOnWeb", "Customer"),
            1 => (parts[0], "Customer"),
            _ => (parts[0], string.Join(' ', parts.Skip(1)))
        };
    }

    private static bool HasEnded(MaxioSubscription subscription) => _endedStates.Contains(subscription.State ?? string.Empty);

    private static bool IsCurrentSubscriptionTo(MaxioProduct product, MaxioSubscription subscription) =>
        !HasEnded(subscription) && string.Equals(subscription.Product?.Handle, product.Handle, StringComparison.OrdinalIgnoreCase);

    private static SubscriptionPlan ToPlan(MaxioProduct product, string? currency) => new(
        Handle: product.Handle!,
        Name: product.Name ?? product.Handle!,
        Description: product.Description,
        Price: FromCents(product.PriceInCents),
        Currency: currency,
        Interval: product.Interval,
        IntervalUnit: product.IntervalUnit ?? string.Empty,
        SetupFee: FromCents(product.InitialChargeInCents),
        TrialPrice: FromCents(product.TrialPriceInCents),
        TrialInterval: product.TrialInterval,
        TrialIntervalUnit: product.TrialInterval is null ? null : product.TrialIntervalUnit,
        RequiresPaymentMethod: product.RequireCreditCard);

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription)
    {
        var cancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false;

        // Maxio keeps returning the old assessment date after a subscription ends. While live, next_assessment_at is
        // when payment will next be attempted, including dunning retries.
        var nextBillingDate = HasEnded(subscription) || cancelAtEndOfPeriod
            ? null
            : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;

        return new CustomerSubscription(
            Id: subscription.Id,
            PlanHandle: subscription.Product?.Handle,
            PlanName: subscription.Product?.Name,
            Price: FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
            Currency: subscription.Currency,
            Interval: subscription.Product?.Interval,
            IntervalUnit: subscription.Product?.IntervalUnit,
            State: subscription.State ?? "unknown",
            NextBillingDate: nextBillingDate,
            CurrentPeriodEndsAt: subscription.CurrentPeriodEndsAt,
            CancelAtEndOfPeriod: cancelAtEndOfPeriod,
            CreatedAt: subscription.CreatedAt,
            CanceledAt: subscription.CanceledAt);
    }

    private static decimal FromCents(long cents) => cents / 100m;

    private static decimal? FromCents(long? cents) => cents is null ? null : FromCents(cents.Value);

    private static Exception Translate(MaxioApiException ex) => ex.IsRejection
        ? new BillingRejectedException(ex.Errors.Count > 0 ? string.Join(" ", ex.Errors) : "The subscription was rejected by the billing system.", ex)
        : new BillingUnavailableException(ex);
}
