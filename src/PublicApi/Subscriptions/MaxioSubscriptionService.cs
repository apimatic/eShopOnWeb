using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PageSize = 200;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ResourceLocks = new(StringComparer.Ordinal);

    private readonly IMaxioApiClient _maxio;
    private readonly IOptions<MaxioOptions> _options;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AppIdentityDbContext _identityDb;
    private readonly IMemoryCache _cache;

    public MaxioSubscriptionService(
        IMaxioApiClient maxio,
        IOptions<MaxioOptions> options,
        UserManager<ApplicationUser> userManager,
        AppIdentityDbContext identityDb,
        IMemoryCache cache)
    {
        _maxio = maxio;
        _options = options;
        _userManager = userManager;
        _identityDb = identityDb;
        _cache = cache;
    }

    public async Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await GetCatalogProductsAsync(cancellationToken);
        return products
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(ToPlanResponse)
            .ToArray();
    }

    public async Task<SubscriptionResponse> SubscribeAsync(ClaimsPrincipal principal, string productHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A product handle is required.", nameof(productHandle));
        }

        var user = await GetCallerAsync(principal);
        var product = (await GetCatalogProductsAsync(cancellationToken))
            .SingleOrDefault(candidate => string.Equals(candidate.Handle, productHandle, StringComparison.Ordinal));
        if (product is null || string.IsNullOrWhiteSpace(product.Handle))
        {
            throw new KeyNotFoundException("The requested plan is not available.");
        }
        if (product.RequireCreditCard)
        {
            throw new InvalidOperationException("This plan requires a payment method, which is not supported by this sign-up flow.");
        }

        var customer = await GetOrCreateCustomerAsync(user, cancellationToken);
        var reference = CreateReference("eshop-sub", user.Id, product.Handle);
        var gate = ResourceLocks.GetOrAdd(reference, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Maxio lookups make a retry after an interrupted response recover the original
            // subscription. The stable reference and lock make simultaneous clicks converge.
            var subscription = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (subscription is null)
            {
                subscription = await _maxio.CreateSubscriptionAsync(new MaxioCreateSubscription
                {
                    ProductHandle = product.Handle,
                    CustomerId = customer.Id,
                    Reference = reference,
                    PaymentCollectionMethod = "remittance"
                }, cancellationToken);
            }

            await SaveMappingAsync(user.Id, "subscription", product.Handle, reference, subscription.Id, cancellationToken);
            return ToSubscriptionResponse(subscription, product);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionResponse>> GetMySubscriptionsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var user = await GetCallerAsync(principal);
        var customerReference = CreateReference("eshop-customer", user.Id);
        var customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionResponse>();
        }

        await SaveMappingAsync(user.Id, "customer", null, customerReference, customer.Id, cancellationToken);
        var catalog = await GetCatalogProductsAsync(cancellationToken);
        var productsByHandle = catalog
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .ToDictionary(product => product.Handle!, StringComparer.Ordinal);
        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var results = new List<SubscriptionResponse>();

        foreach (var envelope in subscriptions)
        {
            if (envelope.Subscription is not { } subscription)
            {
                continue;
            }

            var product = subscription.Product;
            if (product?.Handle is { Length: > 0 } productHandle)
            {
                productsByHandle.TryGetValue(productHandle, out var catalogProduct);
                results.Add(ToSubscriptionResponse(subscription, catalogProduct ?? product));

                if (!string.IsNullOrWhiteSpace(subscription.Reference))
                {
                    await SaveMappingAsync(user.Id, "subscription", productHandle, subscription.Reference,
                        subscription.Id, cancellationToken);
                }
            }
        }

        return results.OrderBy(item => item.NextBillingDate).ToArray();
    }

    private async Task<IReadOnlyList<MaxioProduct>> GetCatalogProductsAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _options.Value.ProductFamilyHandle;
        var cacheKey = $"maxio-products:{_maxio.ApiBaseUrl}:{familyHandle}";
        return await _cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
            var families = await _maxio.ListProductFamiliesAsync(cancellationToken);
            var family = families.Select(item => item.ProductFamily)
                .FirstOrDefault(item => item is not null && string.Equals(item.Handle, familyHandle, StringComparison.Ordinal));
            if (family is null)
            {
                throw new MaxioCatalogException("The configured Maxio product family was not found.");
            }

            var products = new List<MaxioProduct>();
            for (var page = 1; ; page++)
            {
                var pageItems = await _maxio.ListProductsForFamilyAsync(family.Id, page, PageSize, cancellationToken);
                var current = pageItems.Select(item => item.Product)
                    .Where(item => item is not null && item.ArchivedAt is null)
                    .Cast<MaxioProduct>()
                    .ToArray();
                products.AddRange(current);
                if (pageItems.Count < PageSize)
                {
                    break;
                }
            }

            return (IReadOnlyList<MaxioProduct>)products;
        }) ?? Array.Empty<MaxioProduct>();
    }

    private async Task<ApplicationUser> GetCallerAsync(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("The authenticated token does not identify a user.");
        }

        return await _userManager.FindByNameAsync(userName)
            ?? throw new UnauthorizedAccessException("The authenticated user no longer exists.");
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CreateReference("eshop-customer", user.Id);
        var gate = ResourceLocks.GetOrAdd(reference, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var existing = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                await SaveMappingAsync(user.Id, "customer", null, reference, existing.Id, cancellationToken);
                return existing;
            }

            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new InvalidOperationException("The account needs an email address before it can subscribe.");
            }

            var sourceName = user.Email.Split('@')[0].Replace('.', ' ').Trim();
            var parts = sourceName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var firstName = parts.FirstOrDefault() ?? "eShopOnWeb";
            var lastName = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Shopper";
            var created = await _maxio.CreateCustomerAsync(new MaxioCreateCustomer
            {
                FirstName = firstName,
                LastName = lastName,
                Email = user.Email,
                Reference = reference
            }, cancellationToken);
            await SaveMappingAsync(user.Id, "customer", null, reference, created.Id, cancellationToken);
            return created;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task SaveMappingAsync(
        string userId,
        string resourceType,
        string? productHandle,
        string reference,
        int maxioId,
        CancellationToken cancellationToken)
    {
        var key = CreateMappingKey(resourceType, userId, productHandle);
        var mapping = await _identityDb.MaxioResourceMappings.FindAsync(new object?[] { key }, cancellationToken);
        if (mapping is null)
        {
            mapping = new MaxioResourceMapping
            {
                Key = key,
                UserId = userId,
                ResourceType = resourceType,
                ProductHandle = productHandle,
                CreatedAtUtc = DateTime.UtcNow
            };
            _identityDb.MaxioResourceMappings.Add(mapping);
        }

        mapping.Reference = reference;
        mapping.MaxioId = maxioId;
        mapping.ApiBaseUrl = _maxio.ApiBaseUrl;
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private string CreateMappingKey(string resourceType, string userId, string? productHandle) =>
        Sha256Hex($"{_maxio.ApiBaseUrl}\n{resourceType}\n{userId}\n{productHandle}");

    private static string CreateReference(string prefix, params string[] values) =>
        $"{prefix}-{Sha256Hex(string.Join('\n', values))}";

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static SubscriptionPlanResponse ToPlanResponse(MaxioProduct product) =>
        new(product.Handle!, product.Name, product.Description, product.PriceInCents,
            product.Interval, product.IntervalUnit, product.RequireCreditCard);

    private static SubscriptionResponse ToSubscriptionResponse(MaxioSubscription subscription, MaxioProduct product) =>
        new(subscription.Id, product.Handle ?? string.Empty, product.Name, subscription.PriceInCents,
            subscription.Currency, product.Interval, product.IntervalUnit, subscription.State,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt, subscription.Reference);
}
