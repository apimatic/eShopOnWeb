using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Subscription billing with Maxio as the only store.
/// <para>
/// Idempotency relies on Maxio enforcing unique customer and subscription references. Both are derived
/// deterministically, so concurrent requests (even on different servers) compete for the same reference, exactly one
/// create succeeds, and the others resolve to the winner's record.
/// </para>
/// </summary>
internal class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const string SiteCacheKey = "maxio-site";
    private const int ReconcileAttempts = 6;
    private static readonly TimeSpan ReconcileDelay = TimeSpan.FromMilliseconds(500);

    // "End of life" states from the spec's Subscription State, except on_hold and suspended, which can resume.
    // Anything else, including states added in future, counts as an existing subscription.
    private static readonly HashSet<string> EndedStates = new() { "canceled", "expired", "failed_to_create", "trial_ended" };

    private readonly MaxioClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(MaxioClient client,
        IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var productsTask = ListOfferedProductsAsync(cancellationToken);
        var siteTask = GetSiteAsync(cancellationToken);
        await Task.WhenAll(productsTask, siteTask);

        var currency = (await siteTask)?.Currency;
        return (await productsTask)
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Handle, StringComparer.Ordinal)
            .Select(product => ToPlan(product, currency))
            .ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var customer = await _client.FindCustomerAsync(GetCustomerReference(userName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt)
            .Select(ToCustomerSubscription)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        var customerReference = GetCustomerReference(userName);
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var productsTask = ListOfferedProductsAsync(cancellationToken);
        var customerTask = _client.FindCustomerAsync(customerReference, cancellationToken);
        await Task.WhenAll(productsTask, customerTask);

        var product = (await productsTask).FirstOrDefault(candidate => candidate.Handle == planHandle)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);
        var customer = await customerTask;

        long lastEndedId = 0;
        if (customer is not null)
        {
            var subscriptions = (await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken))
                .Where(subscription => subscription.Product is { } subscribed && (subscribed.Id == product.Id || subscribed.Handle == product.Handle))
                .ToList();
            var existing = subscriptions.FirstOrDefault(subscription => !HasEnded(subscription));
            if (existing is { Reference: { } reference } && !IsSettled(existing))
            {
                existing = await PollAsync(() => _client.FindSubscriptionAsync(reference, cancellationToken), IsSettled, cancellationToken)
                    ?? throw new BillingUnavailableException($"Maxio subscription {existing.Id} disappeared while being created.");
            }
            if (existing is not null)
            {
                return new SubscribeResult(ToCustomerSubscription(existing), Created: false);
            }
            lastEndedId = subscriptions.Select(subscription => subscription.Id).DefaultIfEmpty().Max();
        }

        if (product.RequireCreditCard)
        {
            throw new SubscriptionRejectedException($"Plan '{planHandle}' requires a payment method, which cannot be captured here.");
        }

        var site = await GetSiteAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // From here on, finish even if the shopper disconnects rather than abandoning a write half way.
        customer ??= await CreateCustomerAsync(userName, customerReference);
        return await CreateSubscriptionAsync(new CreateSubscription
        {
            ProductHandle = planHandle,
            CustomerId = customer.Id,
            // Maxio never frees a reference, so re-subscribing after a subscription ends needs a new one. Keying it on
            // the last ended subscription keeps it identical across concurrent requests.
            Reference = $"eshopweb:{customer.Id}:{planHandle}:{lastEndedId}",
            // No payment method is captured, and Maxio rejects "automatic" collection without one. Bill by invoice
            // instead, which the spec calls "remittance", or "invoice" on sites with the legacy statements architecture.
            PaymentCollectionMethod = site?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance"
        });
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(string userName, string reference)
    {
        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email ?? userName;
        var (customer, _) = await CreateOrReconcileAsync(
            () => _client.CreateCustomerAsync(new CreateCustomer
            {
                // Maxio requires a name, and eShopOnWeb accounts do not have one.
                FirstName = email.Split('@')[0],
                LastName = "Shopper",
                Email = email,
                Reference = reference
            }, CancellationToken.None),
            () => _client.FindCustomerAsync(reference, CancellationToken.None),
            _ => true);
        return customer;
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(CreateSubscription request)
    {
        var (subscription, created) = await CreateOrReconcileAsync(
            () => _client.CreateSubscriptionAsync(request, CancellationToken.None),
            () => _client.FindSubscriptionAsync(request.Reference, CancellationToken.None),
            IsSettled);
        if (created)
        {
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {PlanHandle} for customer {CustomerId}.",
                subscription.Id, request.ProductHandle, request.CustomerId);
        }
        return new SubscribeResult(ToCustomerSubscription(subscription), created);
    }

    /// <summary>
    /// Creates a record with a unique reference. If the reference is already taken, or the outcome is unknown (timeout,
    /// 5xx), looks the record up instead.
    /// </summary>
    private async Task<(T Record, bool Created)> CreateOrReconcileAsync<T>(Func<Task<T>> create, Func<Task<T?>> find, Func<T, bool> isSettled) where T : class
    {
        Exception failure;
        try
        {
            return (await create(), true);
        }
        catch (MaxioValidationException ex) when (!IsReferenceTaken(ex))
        {
            throw new SubscriptionRejectedException(ex.Message);
        }
        catch (Exception ex) when (ex is MaxioValidationException or BillingUnavailableException)
        {
            failure = ex;
        }

        var record = await PollAsync(find, isSettled, CancellationToken.None)
            ?? throw new BillingUnavailableException("Maxio create could not be confirmed.", failure);
        return (record, false);
    }

    /// <summary>
    /// Looks up a record that a concurrent request may still be creating, giving it a moment to appear and settle.
    /// Returns the last version seen, or null if it never appeared.
    /// </summary>
    private static async Task<T?> PollAsync<T>(Func<Task<T?>> find, Func<T, bool> isSettled, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            var record = await find();
            if (attempt == ReconcileAttempts || (record is not null && isSettled(record)))
            {
                return record;
            }
            await Task.Delay(ReconcileDelay, cancellationToken);
        }
    }

    // "pending" is a transient state during creation; the subscription has no billing dates yet and may still fail.
    private static bool IsSettled(MaxioSubscription subscription) => subscription.State != "pending";

    // The spec gives 422 errors as free text only, so the message is the only way to recognise this case.
    private static bool IsReferenceTaken(MaxioValidationException ex) =>
        ex.Errors.Any(error => error.Contains("reference", StringComparison.OrdinalIgnoreCase));

    private async Task<IEnumerable<MaxioProduct>> ListOfferedProductsAsync(CancellationToken cancellationToken) =>
        (await _client.ListProductsAsync(_settings.ProductFamilyHandle!, cancellationToken))
            .Where(product => product.ArchivedAt is null && !string.IsNullOrEmpty(product.Handle));

    /// <summary>
    /// Site-wide settings, cached because they rarely change. They only refine the result, so failure is not fatal.
    /// </summary>
    private async Task<MaxioSite?> GetSiteAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _cache.GetOrCreateAsync(SiteCacheKey, entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1);
                return _client.ReadSiteAsync(cancellationToken);
            });
        }
        catch (BillingUnavailableException ex)
        {
            _logger.LogWarning(ex, "Could not read Maxio site settings; continuing without them.");
            return null;
        }
    }

    // User names are case-insensitive in eShopOnWeb, but tokens carry whatever casing was typed at login.
    private static string GetCustomerReference(string userName) =>
        $"eshopweb:{Guard.Against.NullOrWhiteSpace(userName, nameof(userName)).Trim().ToLowerInvariant()}";

    private static bool HasEnded(MaxioSubscription subscription) =>
        subscription.State is not null && EndedStates.Contains(subscription.State);

    private static SubscriptionPlan ToPlan(MaxioProduct product, string? currency) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        Price = FromCents(product.PriceInCents),
        Currency = currency,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        SetupFee = FromCents(product.InitialChargeInCents),
        TrialPrice = FromCents(product.TrialPriceInCents),
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialInterval is null ? null : product.TrialIntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static CustomerSubscription ToCustomerSubscription(MaxioSubscription subscription)
    {
        var cancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false;
        // Maxio keeps reporting the old assessment date on subscriptions that will not be billed.
        var willBeBilled = !HasEnded(subscription) && subscription.State != "on_hold" && !cancelAtEndOfPeriod;
        return new CustomerSubscription
        {
            Id = subscription.Id,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            Price = FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            State = subscription.State ?? "unknown",
            NextBillingDate = willBeBilled ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CancelAtEndOfPeriod = cancelAtEndOfPeriod,
            CreatedAt = subscription.CreatedAt
        };
    }

    private static decimal FromCents(long cents) => cents / 100m;

    private static decimal? FromCents(long? cents) => cents / 100m;
}
