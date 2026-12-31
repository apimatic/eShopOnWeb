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
/// Maxio is the system of record: nothing is stored locally, and a shopper is tied to their Maxio customer
/// and subscriptions through the "reference" values Maxio keeps for us.
/// <para>
/// Idempotency rests on Maxio enforcing uniqueness of those references. They are derived only from who is
/// subscribing to what, so concurrent requests - even on different servers - compete for the same reference
/// and at most one creates a record; the others adopt it. A uniqueness_token is not used instead because it
/// expires after 60 minutes and is consumed even by a rejected request, which would block a valid retry.
/// </para>
/// </summary>
internal class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly TimeSpan _planCacheDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromHours(1);

    // Waits before each look for a record that another request, or a failed attempt of ours, may have created.
    private static readonly TimeSpan[] _adoptDelays =
        { TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) };

    // Queues same-shopper requests within this process, so an ordinary double-click never even reaches the
    // reference conflict. Striped: a fixed set of locks shared by hash, so it cannot grow with the user base.
    private static readonly SemaphoreSlim[] _subscriberLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    // States after which a shopper may subscribe to the same plan again. Anything else, including states
    // Maxio may add later, counts as current so that the failure mode is never a duplicate subscription.
    private static readonly HashSet<string> _endedStates =
        new(StringComparer.OrdinalIgnoreCase) { "canceled", "expired", "failed_to_create", "trial_ended" };

    private readonly MaxioApiClient _client;
    private readonly IOptions<MaxioOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(MaxioApiClient client, IOptions<MaxioOptions> options, IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        TranslateErrorsAsync(() => GetPlansAsync(allowCached: true, cancellationToken));

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default) =>
        TranslateErrorsAsync<IReadOnlyList<CustomerSubscription>>(async () =>
        {
            var customer = await _client.FindCustomerAsync(subscriber.Reference, cancellationToken);
            if (customer is null)
            {
                return Array.Empty<CustomerSubscription>();
            }

            var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            return subscriptions
                .Select(ToCustomerSubscription)
                .OrderByDescending(s => s.IsCurrent)
                .ThenByDescending(s => s.Id)
                .ToList();
        });

    public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default) =>
        TranslateErrorsAsync(async () =>
        {
            var plan = await FindPlanAsync(planHandle, cancellationToken)
                ?? throw new SubscriptionPlanNotFoundException(planHandle);

            var subscriberLock = _subscriberLocks[(uint)subscriber.Reference.GetHashCode() % _subscriberLocks.Length];
            await subscriberLock.WaitAsync(cancellationToken);
            try
            {
                return await SubscribeExclusivelyAsync(subscriber, plan, cancellationToken);
            }
            finally
            {
                subscriberLock.Release();
            }
        });

    private async Task<SubscribeResult> SubscribeExclusivelyAsync(Subscriber subscriber, SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(subscriber.Reference, cancellationToken);
        var subscriptions = customer is null
            ? Array.Empty<MaxioSubscription>()
            : await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = subscriptions.FirstOrDefault(s => IsCurrent(s) && s.Product?.Handle == plan.Handle);
        if (existing is not null)
        {
            return new SubscribeResult(ToCustomerSubscription(existing), Created: false);
        }

        // Enforced here because Maxio itself does not apply the plan's setting to remittance subscriptions.
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException($"Plan '{plan.Handle}' requires a payment method, which cannot be provided here.");
        }

        customer ??= await CreateOrAdoptCustomerAsync(subscriber);

        return await CreateOrAdoptSubscriptionAsync(customer, plan, BuildSubscriptionReference(subscriber, plan, subscriptions));
    }

    // From here on the caller's cancellation is ignored: a shopper closing the page mid-request must not
    // leave us not knowing whether the write went through.

    private async Task<MaxioCustomer> CreateOrAdoptCustomerAsync(Subscriber subscriber)
    {
        if (subscriber.Email is null)
        {
            throw new BillingRejectedException("Your account needs an email address before you can subscribe.");
        }

        // Maxio requires a first and last name, which eShopOnWeb accounts do not have.
        var newCustomer = new MaxioNewCustomer(subscriber.Email.Split('@')[0], "Customer", subscriber.Email, subscriber.Reference);
        try
        {
            var customer = await _client.CreateCustomerAsync(newCustomer, CancellationToken.None);
            _logger.LogInformation("Created Maxio customer {CustomerId}", customer.Id);
            return customer;
        }
        catch (MaxioApiException ex) when (ex.IsReferenceTaken || ex.IsOutcomeUnknown)
        {
            return await AdoptAsync(ex, () => _client.FindCustomerAsync(subscriber.Reference, CancellationToken.None));
        }
        catch (MaxioApiException ex) when (ex.IsValidationError)
        {
            throw Rejected(ex);
        }
    }

    private async Task<SubscribeResult> CreateOrAdoptSubscriptionAsync(MaxioCustomer customer, SubscriptionPlan plan, string reference)
    {
        // There is no card capture, so bill by invoice ("remittance"). Under automatic collection Maxio
        // refuses the signup because there is no payment method to charge the first period to.
        var newSubscription = new MaxioNewSubscription(plan.Handle, customer.Id, reference, "remittance");
        try
        {
            var subscription = await _client.CreateSubscriptionAsync(newSubscription, CancellationToken.None);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {PlanHandle} for customer {CustomerId}",
                subscription.Id, plan.Handle, customer.Id);
            return new SubscribeResult(ToCustomerSubscription(subscription), Created: true);
        }
        catch (MaxioApiException ex) when (ex.IsReferenceTaken || ex.IsOutcomeUnknown)
        {
            var subscription = await AdoptAsync(ex, async () =>
                await _client.FindSubscriptionAsync(reference, CancellationToken.None) is { } found && IsCurrent(found) ? found : null);
            return new SubscribeResult(ToCustomerSubscription(subscription), Created: !ex.IsReferenceTaken);
        }
        catch (MaxioApiException ex) when (ex.IsValidationError)
        {
            throw Rejected(ex);
        }
    }

    /// <summary>
    /// Resolves a create call that did not return the record by looking for it under the reference that was sent.
    /// </summary>
    private async Task<T> AdoptAsync<T>(MaxioApiException createFailure, Func<Task<T?>> find) where T : class
    {
        _logger.LogWarning(createFailure, "Maxio create was not confirmed; checking whether the record exists");
        foreach (var delay in _adoptDelays)
        {
            await Task.Delay(delay);
            if (await find() is { } found)
            {
                return found;
            }
        }

        throw new BillingUnavailableException("Your request could not be confirmed yet. Please try again shortly; you will not be subscribed twice.",
            createFailure, TimeSpan.FromSeconds(10));
    }

    private BillingRejectedException Rejected(MaxioApiException ex)
    {
        _logger.LogWarning(ex, "Maxio rejected a signup");
        return new BillingRejectedException($"The billing provider declined the request: {string.Join(" ", ex.Errors)}", ex);
    }

    /// <summary>
    /// The reference is a function of shopper, plan and the previous subscription it replaces (if any). The last
    /// part is needed because Maxio keeps a reference reserved after its subscription ends.
    /// </summary>
    private static string BuildSubscriptionReference(Subscriber subscriber, SubscriptionPlan plan, IEnumerable<MaxioSubscription> subscriptions)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{subscriber.Reference}\n{plan.Handle}"));
        var baseReference = $"eshop-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";

        // Also matched on reference: one of ours may since have been moved to another plan in Maxio.
        var previousId = subscriptions
            .Where(s => s.Product?.Handle == plan.Handle || s.Reference?.StartsWith(baseReference, StringComparison.Ordinal) == true)
            .Select(s => (long?)s.Id)
            .Max();

        return previousId is null ? baseReference : $"{baseReference}-{previousId}";
    }

    private async Task<SubscriptionPlan?> FindPlanAsync(string handle, CancellationToken cancellationToken)
    {
        // A miss may just mean the plan is newer than the cached list.
        return (await GetPlansAsync(allowCached: true, cancellationToken)).FirstOrDefault(p => p.Handle == handle)
            ?? (await GetPlansAsync(allowCached: false, cancellationToken)).FirstOrDefault(p => p.Handle == handle);
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(bool allowCached, CancellationToken cancellationToken)
    {
        const string cacheKey = "maxio:plans";
        if (allowCached && _cache.TryGetValue(cacheKey, out IReadOnlyList<SubscriptionPlan>? cached))
        {
            return cached!;
        }

        // Products carry no currency of their own; their prices are in the site's currency.
        var currency = await _cache.GetOrCreateAsync("maxio:currency", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = _siteCacheDuration;
            return (await _client.ReadSiteAsync(cancellationToken)).Currency;
        });

        var products = await _client.ListProductsAsync(_options.Value.ProductFamilyHandle!, cancellationToken);
        IReadOnlyList<SubscriptionPlan> plans = products
            // Handles are optional in Maxio, but they are how a plan is addressed here.
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                FromCents(p.PriceInCents),
                currency!,
                p.Interval,
                p.IntervalUnit ?? string.Empty,
                FromCents(p.InitialChargeInCents ?? 0),
                p.TrialInterval,
                p.TrialIntervalUnit,
                p.TrialInterval is null ? null : FromCents(p.TrialPriceInCents ?? 0),
                p.RequireCreditCard ?? false))
            .OrderBy(p => p.Price)
            .ThenBy(p => p.Handle, StringComparer.Ordinal)
            .ToList();

        return _cache.Set(cacheKey, plans, _planCacheDuration);
    }

    private static CustomerSubscription ToCustomerSubscription(MaxioSubscription subscription)
    {
        var isCurrent = IsCurrent(subscription);
        var cancelling = subscription.CancelAtEndOfPeriod ?? false;

        // Maxio keeps reporting an assessment date for subscriptions it is not going to bill.
        var willBill = isCurrent && !cancelling && !string.Equals(subscription.State, "on_hold", StringComparison.OrdinalIgnoreCase);

        return new CustomerSubscription(
            subscription.Id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            subscription.State,
            isCurrent,
            willBill ? (subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt)?.ToUniversalTime() : null,
            subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
            cancelling,
            subscription.CreatedAt?.ToUniversalTime());
    }

    private static bool IsCurrent(MaxioSubscription subscription) => !_endedStates.Contains(subscription.State);

    private static decimal FromCents(long cents) => cents / 100m;

    /// <summary>
    /// Turns provider failures into application exceptions, logging the detail that shoppers should not see.
    /// </summary>
    private async Task<T> TranslateErrorsAsync<T>(Func<Task<T>> action)
    {
        const string unavailable = "Subscription billing is temporarily unavailable. Please try again later.";
        try
        {
            return await action();
        }
        catch (OptionsValidationException ex)
        {
            _logger.LogError(ex, "Maxio billing is not configured correctly");
            throw new BillingUnavailableException(unavailable, ex);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogError(ex, "Maxio request failed");
            throw new BillingUnavailableException(unavailable, ex, ex.RetryAfter);
        }
    }
}
