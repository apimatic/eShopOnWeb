using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Serializes Maxio billing operations per user so concurrent requests (e.g. a
/// double-clicked Subscribe button) cannot race the "ensure customer / check existing
/// subscription" logic and create duplicates.
/// </summary>
public class MaxioUserLocks
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public SemaphoreSlim GetLock(string key) => _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
}

/// <summary>
/// Maxio-backed implementation of <see cref="ISubscriptionBillingService"/>.
///
/// Idempotency model:
///  - The Maxio customer is matched by its <c>reference</c> field, which is set to the
///    eShopOnWeb username. A customer is only created when the lookup 404s.
///  - A subscription is only created when the customer has no existing non-canceled
///    subscription for the requested plan; otherwise the existing one is returned.
///  - Per-user locks make the check-then-act sequence safe under concurrent requests.
///
/// No local persistence of the user ↔ subscription mapping is required: Maxio is the
/// billing system of record and the reference is derived from stable identity data.
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const string FamilyCacheKeyPrefix = "maxio:family:";
    private static readonly TimeSpan FamilyCacheDuration = TimeSpan.FromMinutes(30);

    /// <summary>Subscription states that count as "already subscribed" for a given plan.</summary>
    private static readonly HashSet<string> ActiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "past_due",
        "on_hold"
    };

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly MaxioUserLocks _locks;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioClient client,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        MaxioUserLocks locks,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _options = options.Value;
        _cache = cache;
        _locks = locks;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        _options.Validate();

        var family = await ResolveProductFamilyAsync(cancellationToken);
        var products = await _client.ListProductsForProductFamilyAsync(family.Id, cancellationToken);

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .Select(p => new MaxioPlan(
                p.Id,
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                p.PriceInCents,
                p.Interval,
                p.IntervalUnit,
                p.RequireCreditCard,
                p.Taxable))
            .ToList();
    }

    public async Task<SubscribeOutcome> SubscribeAsync(SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        _options.Validate();

        if (string.IsNullOrWhiteSpace(request.Username))
        {
            throw new ArgumentException("A username is required to subscribe.", nameof(request));
        }

        var userLock = _locks.GetLock(request.Username);
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(request, cancellationToken);
            var plan = await FindPlanAsync(request.PlanHandle, cancellationToken)
                       ?? throw new MaxioPlanNotFoundException(request.PlanHandle);

            var existing = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var duplicate = existing.FirstOrDefault(s =>
                string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                && s.State is not null
                && ActiveStates.Contains(s.State));

            if (duplicate is not null)
            {
                _logger.LogInformation(
                    "User {Username} already has subscription {SubscriptionId} for plan {PlanHandle}; returning existing subscription.",
                    request.Username, duplicate.Id, plan.Handle);
                return new SubscribeOutcome(duplicate, WasNewlyCreated: false);
            }

            var created = await _client.CreateSubscriptionAsync(new MaxioSubscriptionRequest
            {
                Subscription = new MaxioSubscriptionRequest.SubscriptionPayload
                {
                    CustomerId = customer.Id,
                    ProductId = plan.Id,
                    Reference = BuildSubscriptionReference(request.Username, plan.Handle),
                    // The eShopOnWeb plans do not require a payment method, so the initial
                    // invoice is issued for manual collection instead of auto-charge.
                    // ("automatic" collection is rejected by Maxio with 422 when no card is on file.)
                    PaymentCollectionMethod = "remittance"
                }
            }, cancellationToken);

            _logger.LogInformation(
                "Created subscription {SubscriptionId} (state {State}) for user {Username} on plan {PlanHandle}.",
                created.Id, created.State, request.Username, plan.Handle);

            return new SubscribeOutcome(created, WasNewlyCreated: true);
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string username, CancellationToken cancellationToken = default)
    {
        _options.Validate();

        if (string.IsNullOrWhiteSpace(username))
        {
            return Array.Empty<MaxioSubscription>();
        }

        var customer = await _client.FindCustomerByReferenceAsync(username, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscribeRequest request, CancellationToken cancellationToken)
    {
        var existing = await _client.FindCustomerByReferenceAsync(request.Username, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = SplitName(request.Email);
        var customer = await _client.CreateCustomerAsync(new MaxioCustomerRequest
        {
            Customer = new MaxioCustomerRequest.CustomerPayload
            {
                FirstName = firstName,
                LastName = lastName,
                Email = string.IsNullOrWhiteSpace(request.Email) ? request.Username : request.Email,
                Reference = request.Username
            }
        }, cancellationToken);

        _logger.LogInformation("Created Maxio customer {CustomerId} (reference {Reference}) for user {Username}.", customer.Id, customer.Reference, request.Username);
        return customer;
    }

    private async Task<MaxioProduct?> FindPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return null;
        }

        var family = await ResolveProductFamilyAsync(cancellationToken);
        var products = await _client.ListProductsForProductFamilyAsync(family.Id, cancellationToken);
        return products.FirstOrDefault(p =>
            p.ArchivedAt is null
            && string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<MaxioProductFamily> ResolveProductFamilyAsync(CancellationToken cancellationToken)
    {
        var handle = _options.ProductFamilyHandle!.Trim();
        var cacheKey = FamilyCacheKeyPrefix + handle;

        if (_cache.TryGetValue(cacheKey, out MaxioProductFamily? cached) && cached is not null)
        {
            return cached;
        }

        var families = await _client.ListProductFamiliesAsync(cancellationToken);
        var family = families.FirstOrDefault(f =>
            string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase) && f.ArchivedAt is null)
                     ?? throw new InvalidOperationException(
                         $"Maxio product family with handle '{handle}' was not found on site '{_options.Subdomain}'.");

        _cache.Set(cacheKey, family, FamilyCacheDuration);
        return family;
    }

    /// <summary>
    /// Builds a readable, Maxio-reference-safe subscription reference. Maxio enforces
    /// site-wide uniqueness of subscription references (canceled subscriptions keep
    /// theirs), so the reference carries a timestamp and must never be deterministic.
    /// </summary>
    private static string BuildSubscriptionReference(string username, string planHandle)
    {
        var sanitized = new string(username.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray());
        var reference = $"eshop-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{sanitized}-{planHandle}";
        return reference.Length <= 100 ? reference : reference[..100];
    }

    /// <summary>Derives a first/last name from an email address or username.</summary>
    public static (string FirstName, string LastName) SplitName(string? emailOrUsername)
    {
        var localPart = (emailOrUsername ?? string.Empty).Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);

        return parts.Length switch
        {
            0 => ("eShop", "Customer"),
            1 => (Capitalize(parts[0]), "Customer"),
            _ => (Capitalize(parts[0]), Capitalize(parts[^1]))
        };

        static string Capitalize(string value) =>
            string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value[1..];
    }
}