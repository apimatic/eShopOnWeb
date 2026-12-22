using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Default <see cref="IMaxioBillingService"/>. Singleton: it holds process-wide
/// state used to coalesce concurrent identical subscribe requests (a browser
/// double-click issues two near-simultaneous POSTs) so that neither duplicate
/// Maxio customers nor duplicate subscriptions can be created.
/// </summary>
public class MaxioBillingService : IMaxioBillingService
{
    /// <summary>
    /// Maxio subscription states that are terminal: a subscription in one of
    /// these states no longer holds the plan, so the shopper may subscribe to
    /// it again (a new subscription is created).
    /// </summary>
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "trial_ended",
        "failed_to_create",
    };

    /// <summary>
    /// The eShopOnWeb plans do not require a payment method, so subscriptions
    /// are enrolled with remittance collection (invoices are issued, no
    /// automatic payment is attempted) — the card-less signup shape documented
    /// by the Maxio specification's create-subscription example.
    /// </summary>
    private const string PaymentCollectionMethod = "remittance";

    private const int ProductsPageSize = 100;

    /// <summary>Safety cap on product paging (10,000 products) to avoid unbounded loops.</summary>
    private const int MaxProductPages = 100;

    private static readonly TimeSpan PlanCacheDuration = TimeSpan.FromMinutes(5);

    private readonly IMaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingService> _logger;

    /// <summary>
    /// Coalesces concurrent subscribe calls for the same (user, plan) so that a
    /// double-click results in a single Maxio customer/subscription.
    /// </summary>
    private readonly ConcurrentDictionary<string, Lazy<Task<MaxioSubscriptionInfo>>> _inFlightSubscriptions = new();

    public MaxioBillingService(
        IMaxioClient client,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioBillingService> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioPlanInfo>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();
        var cacheKey = $"maxio:subscription-plans:{familyHandle}";

        if (_cache.TryGetValue(cacheKey, out IReadOnlyList<MaxioPlanInfo>? cached) && cached is not null)
        {
            return cached;
        }

        var plans = new List<MaxioPlanInfo>();

        // The Maxio API has no server-side "products by family" filter, so pages
        // are scanned and filtered client-side on the nested product family handle.
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var products = await _client.ListProductsAsync(page, ProductsPageSize, cancellationToken);
            if (products.Count == 0)
            {
                break;
            }

            foreach (var product in products)
            {
                if (product.ArchivedAt is not null)
                {
                    continue;
                }

                if (!string.Equals(product.ProductFamily?.Handle, familyHandle, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(product.Handle))
                {
                    // Subscribing requires the product handle; skip unusable products.
                    continue;
                }

                plans.Add(ToPlanInfo(product));
            }

            if (products.Count < ProductsPageSize)
            {
                break;
            }
        }

        var result = plans
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _cache.Set(cacheKey, (IReadOnlyList<MaxioPlanInfo>)result, PlanCacheDuration);

        _logger.LogInformation("Listed {Count} subscription plan(s) from Maxio product family '{FamilyHandle}'.", result.Count, familyHandle);

        return result;
    }

    /// <inheritdoc />
    public async Task<MaxioSubscriptionInfo> SubscribeAsync(MaxioUserProfile user, string planHandle, CancellationToken cancellationToken = default)
    {
        if (user is null)
        {
            throw new ArgumentNullException(nameof(user));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required to subscribe.", nameof(planHandle));
        }

        var key = $"{user.UserId}|{planHandle}";

        // Coalesce concurrent identical requests (e.g. a double-click): the
        // second caller awaits the first caller's task instead of racing it.
        var inFlight = _inFlightSubscriptions.GetOrAdd(
            key,
            _ => new Lazy<Task<MaxioSubscriptionInfo>>(() => SubscribeCoreAsync(user, planHandle, cancellationToken)));

        try
        {
            return await inFlight.Value.ConfigureAwait(false);
        }
        finally
        {
            // Remove this entry once awaited so later subscribes start fresh.
            // The value comparison ensures a newer entry (created after this one
            // completed) is never evicted by mistake.
            _inFlightSubscriptions.TryRemove(new KeyValuePair<string, Lazy<Task<MaxioSubscriptionInfo>>>(key, inFlight));
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscriptionInfo>> GetSubscriptionsAsync(MaxioUserProfile user, CancellationToken cancellationToken = default)
    {
        if (user is null)
        {
            throw new ArgumentNullException(nameof(user));
        }

        var customer = await _client.FindCustomerByReferenceAsync(user.CustomerReference, cancellationToken);
        if (customer is null)
        {
            // The shopper has never subscribed; there is nothing to list.
            return Array.Empty<MaxioSubscriptionInfo>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .Select(ToSubscriptionInfo)
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<MaxioSubscriptionInfo> SubscribeCoreAsync(MaxioUserProfile user, string planHandle, CancellationToken cancellationToken)
    {
        var customer = await EnsureCustomerAsync(user, cancellationToken);

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = subscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase) &&
            !IsTerminalState(subscription.State));

        if (existing is not null)
        {
            _logger.LogInformation(
                "User '{UserId}' already holds a live subscription {SubscriptionId} (state '{State}') to plan '{PlanHandle}'; returning the existing subscription.",
                user.UserId,
                existing.Id,
                existing.State,
                planHandle);

            return ToSubscriptionInfo(existing);
        }

        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = planHandle,
                CustomerId = customer.Id,
                PaymentCollectionMethod = PaymentCollectionMethod,
            },
        };

        var created = await _client.CreateSubscriptionAsync(request, cancellationToken);

        _logger.LogInformation(
            "Enrolled user '{UserId}' in plan '{PlanHandle}' with Maxio subscription {SubscriptionId} (state '{State}').",
            user.UserId,
            planHandle,
            created.Id,
            created.State);

        return ToSubscriptionInfo(created);
    }

    /// <summary>
    /// Idempotently ensures the Maxio customer for the eShopOnWeb user exists:
    /// look up by reference first (the reference is the user id and is unique
    /// per Maxio site), creating the customer only when absent. A 422 on create
    /// means a concurrent request won the race — the customer is then read back
    /// instead of failing the subscribe.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(MaxioUserProfile user, CancellationToken cancellationToken)
    {
        var existing = await _client.FindCustomerByReferenceAsync(user.CustomerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                FirstName = user.FirstName,
                LastName = user.LastName,
                Email = user.Email ?? user.UserName ?? $"{user.UserId}@eshop.invalid",
                Reference = user.CustomerReference,
            },
        };

        try
        {
            var created = await _client.CreateCustomerAsync(request, cancellationToken);
            _logger.LogInformation("Provisioned Maxio customer {CustomerId} for eShopOnWeb user '{UserId}'.", created.Id, user.UserId);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var raced = await _client.FindCustomerByReferenceAsync(user.CustomerReference, cancellationToken);
            if (raced is not null)
            {
                _logger.LogInformation(
                    "Maxio customer for eShopOnWeb user '{UserId}' was provisioned concurrently; using existing customer {CustomerId}.",
                    user.UserId,
                    raced.Id);
                return raced;
            }

            throw;
        }
    }

    private static bool IsTerminalState(string? state) =>
        state is not null && TerminalStates.Contains(state);

    private string RequireProductFamilyHandle()
    {
        var handle = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new InvalidOperationException(
                $"Maxio is not fully configured. Set '{MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)}' " +
                "(or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable) to the handle of the product family " +
                "that contains the subscription plans.");
        }

        return handle;
    }

    private static MaxioPlanInfo ToPlanInfo(MaxioProduct product) => new(
        product.Id,
        product.Handle ?? string.Empty,
        product.Name,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit,
        product.InitialChargeInCents,
        product.TrialPriceInCents,
        product.TrialInterval,
        product.TrialIntervalUnit,
        product.Taxable);

    private static MaxioSubscriptionInfo ToSubscriptionInfo(MaxioSubscription subscription) => new(
        subscription.Id,
        subscription.State,
        subscription.Customer?.Id,
        subscription.Product is null ? null : ToPlanInfo(subscription.Product),
        subscription.CurrentPeriodStartedAt,
        subscription.CurrentPeriodEndsAt,
        subscription.NextAssessmentAt,
        subscription.ActivatedAt,
        subscription.CreatedAt,
        subscription.CancelAtEndOfPeriod);
}