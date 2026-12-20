using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken cancellationToken);
}

/// <summary>
/// Orchestrates Maxio as the billing system of record. All identity is derived from the
/// authenticated username; no local userId-to-subscription table is needed because Maxio
/// stores stable, app-owned reference values on customers and subscriptions.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;

    private readonly IMaxioApiClient _api;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioApiClient api,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<SubscriptionService> logger)
    {
        _api = api;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle)}/products.json";
        var products = await ListPagedAsync<MaxioProductEnvelope>(path, cancellationToken);

        return products
            .Select(p => p.Product)
            .Where(p => !string.IsNullOrWhiteSpace(p.Handle) && p.ArchivedAt is null)
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SubscriptionPlanDto
            {
                Handle = p.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit,
                PricePointName = p.PricePointName,
                RequiresPaymentMethod = p.RequiresPaymentMethod
            })
            .ToList();
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("An authenticated user is required.", nameof(userName));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        // Verify the requested plan against the configured catalog before creating anything.
        var plans = await ListPlansAsync(cancellationToken);
        if (plans.All(p => !string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase)))
        {
            throw new SubscriptionPlanNotFoundException(planHandle);
        }

        var customer = await EnsureCustomerAsync(userName, cancellationToken);
        var customerSubscriptions = await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        var baseReference = $"eshop-subscription:{BuildCustomerReference(userName)}:{planHandle}";

        // A current subscription with our reference means this user already enrolled in
        // this plan. Return it instead of enrolling again (double-click / retry safe).
        var current = customerSubscriptions.FirstOrDefault(
            s => string.Equals(s.Reference, baseReference, StringComparison.OrdinalIgnoreCase)
                 && IsCurrent(s.State));
        if (current is not null)
        {
            _logger.LogInformation("Subscription {SubscriptionId} already exists for this user and plan.", current.Id);
            return Map(current);
        }

        // If the user previously cancelled this plan, use the next generation of the
        // reference so a fresh enrollment is distinct but still deterministic.
        var generation = 1;
        while (customerSubscriptions.Any(s => string.Equals(
            s.Reference, BuildSubscriptionReference(baseReference, generation), StringComparison.OrdinalIgnoreCase)))
        {
            generation++;
        }

        var subscriptionReference = BuildSubscriptionReference(baseReference, generation);
        var created = await CreateSubscriptionAsync(
            customer.Id,
            planHandle,
            subscriptionReference,
            cancellationToken);

        // Read back from Maxio so the response reflects authoritative billing state.
        var verified = await _api.GetAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions/{created.Id}.json", cancellationToken);
        return Map(verified.Subscription);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("An authenticated user is required.", nameof(userName));
        }

        var customer = await FindCustomerAsync(BuildCustomerReference(userName), cancellationToken);
        if (customer is null)
        {
            return [];
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(Map).ToList().AsReadOnly();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string userName, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(userName);
        var customer = await FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var attributes = BuildCustomerAttributes(userName, reference);
        try
        {
            var request = new MaxioCreateCustomerRequest(attributes)
            {
                UniquenessToken = DeterministicToken($"customer:{reference}")
            };
            var created = await _api.PostAsync<MaxioCustomerEnvelope>(
                "customers.json",
                request,
                cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} for an eShopOnWeb user.", created.Customer.Id);
            return created.Customer;
        }
        catch (MaxioApiException ex) when (ex.IsDuplicate || ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A concurrent request may have created the customer (unique reference), or our
            // duplicate-prevention token was replayed. Reconcile by reading, never by retrying.
            customer = await FindCustomerAsync(reference, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    private async Task<MaxioSubscription> CreateSubscriptionAsync(
        long customerId,
        string planHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        var request = new MaxioCreateSubscriptionRequest(new MaxioSubscriptionAttributes
        {
            ProductHandle = planHandle,
            CustomerId = customerId,
            Reference = reference,
            PaymentCollectionMethod = await GetPaymentCollectionMethodAsync(cancellationToken)
        })
        {
            UniquenessToken = DeterministicToken($"subscription:{reference}")
        };

        try
        {
            var created = await _api.PostAsync<MaxioSubscriptionEnvelope>(
                "subscriptions.json",
                request,
                cancellationToken);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for plan {PlanHandle}.",
                created.Subscription.Id,
                planHandle);
            return created.Subscription;
        }
        catch (MaxioApiException ex) when (ex.IsDuplicate
            || ex.StatusCode == HttpStatusCode.RequestTimeout
            || ex.StatusCode == HttpStatusCode.BadGateway)
        {
            // The original POST may have succeeded. Reconcile using our stored reference.
            var existing = (await ListCustomerSubscriptionsAsync(customerId, cancellationToken))
                .FirstOrDefault(s => string.Equals(s.Reference, reference, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                _logger.LogInformation(
                    "Reconciled Maxio subscription {SubscriptionId} after an ambiguous response.",
                    existing.Id);
                return existing;
            }

            throw;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var found = await _api.GetAsync<MaxioCustomerEnvelope>(
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
                cancellationToken);
            return found.Customer;
        }
        catch (MaxioApiException ex) when (ex.IsNotFound)
        {
            return null;
        }
    }

    private async Task<List<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        // "handle:"-style handles are used for catalog resources; customer endpoint paths use
        // the numeric Maxio id returned by lookup/create.
        var path = $"customers/{customerId}/subscriptions.json";
        var envelopes = await ListPagedAsync<MaxioSubscriptionEnvelope>(path, cancellationToken);
        return envelopes.Select(e => e.Subscription).ToList();
    }

    private async Task<List<T>> ListPagedAsync<T>(string path, CancellationToken cancellationToken)
    {
        var all = new List<T>();

        for (var page = 1; ; page++)
        {
            var separator = path.Contains('?') ? '&' : '?';
            var batch = await _api.GetAsync<List<T>>(
                $"{path}{separator}page={page}&per_page={PageSize}",
                cancellationToken);
            all.AddRange(batch);

            if (batch.Count < PageSize)
            {
                return all;
            }
        }
    }

    // Card capture is deliberately avoided: the seeded plans do not require a payment
    // method, so invoices are issued at renewal (remittance/invoice) instead.
    private async Task<string> GetPaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        const string cacheKey = "maxio:payment-collection-method";
        if (_cache.TryGetValue(cacheKey, out string? method) && method is not null)
        {
            return method;
        }

        var site = await _api.GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken);
        method = site.Site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        _cache.Set(cacheKey, method, TimeSpan.FromHours(1));
        return method;
    }

    private static MaxioCustomerAttributes BuildCustomerAttributes(string userName, string reference)
    {
        var email = userName.Trim();
        var localPart = email.Split('@')[0];
        var first = localPart.Split(['.', '_', '+', '-'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

        return new MaxioCustomerAttributes
        {
            FirstName = string.IsNullOrWhiteSpace(first) ? "eShop" : first,
            LastName = "Customer",
            Email = email,
            Reference = reference
        };
    }

    private static string BuildCustomerReference(string userName)
    {
        var normalized = userName.Trim().ToLowerInvariant();
        if (normalized.Length <= 200)
        {
            return $"eshop-web:{normalized}";
        }

        // Keep the reference within Maxio's practical length limits for unusually long names.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        return $"eshop-web:{hash}";
    }

    private static string BuildSubscriptionReference(string baseReference, int generation)
        => generation == 1 ? baseReference : $"{baseReference}:{generation}";

    private static bool IsCurrent(string? state)
        => !string.IsNullOrWhiteSpace(state)
           && !state.Equals("canceled", StringComparison.OrdinalIgnoreCase)
           && !state.Equals("expired", StringComparison.OrdinalIgnoreCase);

    private static string DeterministicToken(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        Span<byte> guidBytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(guidBytes);
        guidBytes[7] = (byte)((guidBytes[7] & 0x0F) | 0x40); // UUID version 4
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(guidBytes).ToString();
    }

    private static SubscriptionDto Map(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        var price = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            PlanHandle = product?.Handle ?? string.Empty,
            PlanName = product?.Name ?? "Unknown plan",
            PriceInCents = price,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit,
            State = subscription.State,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt
        };
    }
}
