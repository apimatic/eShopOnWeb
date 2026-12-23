using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private const string CustomerReferencePrefix = "eshoponweb-user:";
    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromMinutes(1);
    private readonly MaxioApiClient _maxio;
    private readonly AppIdentityDbContext _identityDbContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IMemoryCache _cache;

    public SubscriptionBillingService(
        MaxioApiClient maxio,
        AppIdentityDbContext identityDbContext,
        UserManager<ApplicationUser> userManager,
        IMemoryCache cache)
    {
        _maxio = maxio;
        _identityDbContext = identityDbContext;
        _userManager = userManager;
        _cache = cache;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var catalog = await GetCatalogAsync(cancellationToken);
        return catalog.Products
            .Where(product => product.ArchivedAt is null && product.Interval > 0 && !string.IsNullOrWhiteSpace(product.IntervalUnit))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => ToPlanDto(product, catalog.Currency))
            .ToArray();
    }

    public async Task<SubscriptionDto> SubscribeAsync(string? authenticatedName, string planHandle, CancellationToken cancellationToken)
    {
        var user = await ResolveUserAsync(authenticatedName);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.BadRequest, "A plan handle is required.");
        }

        var catalog = await GetCatalogAsync(cancellationToken);
        var plan = catalog.Products.FirstOrDefault(product =>
            product.ArchivedAt is null && string.Equals(product.Handle, planHandle.Trim(), StringComparison.Ordinal));

        if (plan is null)
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.NotFound, "The requested subscription plan was not found.");
        }

        if (plan.Interval <= 0 || string.IsNullOrWhiteSpace(plan.IntervalUnit))
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.Conflict, "The selected product is not a recurring subscription plan.");
        }

        var customer = await EnsureCustomerAsync(user, cancellationToken);
        var existingSubscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var existingForPlan = existingSubscriptions
            .Where(subscription => string.Equals(GetProductHandle(subscription, catalog.Products), plan.Handle, StringComparison.Ordinal))
            .OrderByDescending(subscription => subscription.CreatedAt)
            .ToArray();

        var liveSubscription = existingForPlan.FirstOrDefault(subscription => !IsEndOfLife(subscription.State));
        if (liveSubscription is not null)
        {
            var existingLink = await GetLinkAsync(user.Id, plan.Handle, cancellationToken);
            await SaveLinkForSubscriptionAsync(user.Id, plan.Handle, existingLink, liveSubscription, cancellationToken);
            return ToSubscriptionDto(liveSubscription, plan, catalog.Currency, plan.Handle);
        }

        var link = await GetOrCreateLinkAsync(user.Id, plan.Handle, cancellationToken);
        var linkedRemoteSubscription = await FindSubscriptionByReferenceAsync(link.SubscriptionReference, cancellationToken);

        if (linkedRemoteSubscription is not null)
        {
            EnsureSubscriptionMatches(linkedRemoteSubscription, customer.Id, plan, catalog.Products);
            if (!IsEndOfLife(linkedRemoteSubscription.State))
            {
                await SaveLinkForSubscriptionAsync(user.Id, plan.Handle, link, linkedRemoteSubscription, cancellationToken);
                return ToSubscriptionDto(linkedRemoteSubscription, plan, catalog.Currency, plan.Handle);
            }

            ResetLink(link);
            await _identityDbContext.SaveChangesAsync(cancellationToken);
        }

        MaxioSubscription created;
        try
        {
            created = await _maxio.CreateSubscriptionAsync(
                customer.Id,
                plan.Handle,
                link.SubscriptionReference,
                link.UniquenessToken,
                catalog.PaymentCollectionMethod,
                cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio spends a uniqueness token even when validation rejects the request.
            ResetLink(link);
            await _identityDbContext.SaveChangesAsync(cancellationToken);
            var detail = string.IsNullOrWhiteSpace(exception.Details)
                ? "Maxio could not enroll this account in the selected plan."
                : "Maxio could not enroll this account in the selected plan: " + exception.Details;
            throw new SubscriptionBillingException((int)HttpStatusCode.UnprocessableEntity, detail);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.Conflict || exception.StatusCode == HttpStatusCode.BadGateway)
        {
            var recovered = await TryRecoverSubscriptionAsync(link.SubscriptionReference, cancellationToken);
            if (recovered is null)
            {
                throw new SubscriptionBillingException((int)HttpStatusCode.ServiceUnavailable, "Maxio has not confirmed the result yet. Retry the same request shortly.");
            }

            EnsureSubscriptionMatches(recovered, customer.Id, plan, catalog.Products);
            await SaveLinkForSubscriptionAsync(user.Id, plan.Handle, link, recovered, cancellationToken);
            return ToSubscriptionDto(recovered, plan, catalog.Currency, plan.Handle);
        }
        catch (Exception exception) when (IsAmbiguousTransportFailure(exception, cancellationToken))
        {
            var recovered = await TryRecoverSubscriptionAsync(link.SubscriptionReference, cancellationToken);
            if (recovered is null)
            {
                throw new SubscriptionBillingException((int)HttpStatusCode.ServiceUnavailable, "Maxio has not confirmed the result yet. Retry the same request shortly.");
            }

            EnsureSubscriptionMatches(recovered, customer.Id, plan, catalog.Products);
            await SaveLinkForSubscriptionAsync(user.Id, plan.Handle, link, recovered, cancellationToken);
            return ToSubscriptionDto(recovered, plan, catalog.Currency, plan.Handle);
        }

        EnsureSubscriptionMatches(created, customer.Id, plan, catalog.Products);
        await SaveLinkForSubscriptionAsync(user.Id, plan.Handle, link, created, cancellationToken);
        return ToSubscriptionDto(created, plan, catalog.Currency, plan.Handle);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string? authenticatedName, CancellationToken cancellationToken)
    {
        var user = await ResolveUserAsync(authenticatedName);
        var customerReference = GetCustomerReference(user);
        var customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var catalog = await GetCatalogAsync(cancellationToken);
        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var links = await _identityDbContext.MaxioSubscriptionLinks
            .Where(link => link.UserId == user.Id)
            .ToListAsync(cancellationToken);

        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt)
            .Select(subscription =>
            {
                var link = FindLinkForSubscription(links, subscription);
                var productHandle = GetProductHandle(subscription, catalog.Products) ?? link?.ProductHandle ?? string.Empty;
                var plan = catalog.Products.FirstOrDefault(product =>
                    string.Equals(product.Handle, productHandle, StringComparison.Ordinal));

                return ToSubscriptionDto(subscription, plan, catalog.Currency, productHandle);
            })
            .ToArray();
    }

    private async Task<MaxioCatalog> GetCatalogAsync(CancellationToken cancellationToken)
    {
        const string cacheKey = "maxio-catalog";
        if (_cache.TryGetValue(cacheKey, out MaxioCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var site = await _maxio.ReadSiteAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Currency))
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio did not return the site's currency.");
        }

        var products = await _maxio.ListProductsForFamilyAsync(cancellationToken);
        var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var catalog = new MaxioCatalog(site.Currency, paymentCollectionMethod, products);
        _cache.Set(cacheKey, catalog, CatalogCacheDuration);
        return catalog;
    }

    private async Task<ApplicationUser> ResolveUserAsync(string? authenticatedName)
    {
        if (string.IsNullOrWhiteSpace(authenticatedName))
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.Unauthorized, "An authenticated eShop user is required.");
        }

        var user = await _userManager.FindByNameAsync(authenticatedName);
        if (user is null)
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.Unauthorized, "The authenticated eShop user could not be found.");
        }

        return user;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = GetCustomerReference(user);
        var existing = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.UnprocessableEntity, "Your eShop account needs an email address before subscribing.");
        }

        var localName = (user.UserName ?? email).Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localName) ? "eShop" : localName.Trim();
        var input = new MaxioCustomerInput
        {
            FirstName = firstName.Length > 255 ? firstName[..255] : firstName,
            LastName = "Customer",
            Email = email,
            Reference = reference
        };

        try
        {
            var created = await _maxio.CreateCustomerAsync(input, GuidUtility.StableGuid("maxio-customer:" + reference), cancellationToken);
            if (created.Id <= 0)
            {
                var recovered = await TryFindCustomerAsync(reference, cancellationToken);
                return recovered ?? throw new SubscriptionBillingException((int)HttpStatusCode.ServiceUnavailable, "Maxio has not confirmed the customer yet. Retry the request shortly.");
            }

            return created;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.Conflict || exception.StatusCode == HttpStatusCode.BadGateway)
        {
            var recovered = await TryFindCustomerAsync(reference, cancellationToken);
            if (recovered is not null)
            {
                return recovered;
            }

            throw new SubscriptionBillingException((int)HttpStatusCode.ServiceUnavailable, "Maxio has not confirmed the customer yet. Retry the request shortly.");
        }
        catch (Exception exception) when (IsAmbiguousTransportFailure(exception, cancellationToken))
        {
            var recovered = await TryFindCustomerAsync(reference, cancellationToken);
            if (recovered is not null)
            {
                return recovered;
            }

            throw new SubscriptionBillingException((int)HttpStatusCode.ServiceUnavailable, "Maxio has not confirmed the customer yet. Retry the request shortly.");
        }
    }

    private async Task<MaxioCustomer?> TryFindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException || exception is TaskCanceledException)
        {
            return null;
        }
    }

    private async Task<MaxioSubscription?> TryRecoverSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException || exception is TaskCanceledException)
        {
            return null;
        }
    }

    private async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<MaxioSubscriptionLink?> GetLinkAsync(string userId, string productHandle, CancellationToken cancellationToken)
    {
        return await _identityDbContext.MaxioSubscriptionLinks
            .SingleOrDefaultAsync(link => link.UserId == userId && link.ProductHandle == productHandle, cancellationToken);
    }

    private async Task<MaxioSubscriptionLink> GetOrCreateLinkAsync(string userId, string productHandle, CancellationToken cancellationToken)
    {
        var link = await GetLinkAsync(userId, productHandle, cancellationToken);
        if (link is not null)
        {
            return link;
        }

        var now = DateTimeOffset.UtcNow;
        link = new MaxioSubscriptionLink
        {
            UserId = userId,
            ProductHandle = productHandle,
            SubscriptionReference = Guid.NewGuid().ToString("D"),
            UniquenessToken = Guid.NewGuid().ToString("D"),
            CreatedAt = now,
            UpdatedAt = now
        };

        _identityDbContext.MaxioSubscriptionLinks.Add(link);
        try
        {
            await _identityDbContext.SaveChangesAsync(cancellationToken);
            return link;
        }
        catch (DbUpdateException)
        {
            _identityDbContext.Entry(link).State = EntityState.Detached;
            var concurrentlyCreated = await GetLinkAsync(userId, productHandle, cancellationToken);
            if (concurrentlyCreated is null)
            {
                throw;
            }

            return concurrentlyCreated;
        }
    }

    private async Task SaveLinkForSubscriptionAsync(
        string userId,
        string productHandle,
        MaxioSubscriptionLink? link,
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        link ??= await GetOrCreateLinkAsync(userId, productHandle, cancellationToken);
        if (!string.IsNullOrWhiteSpace(subscription.Reference))
        {
            link.SubscriptionReference = subscription.Reference;
        }
        else if (string.IsNullOrWhiteSpace(link.SubscriptionReference))
        {
            link.SubscriptionReference = "maxio-subscription:" + subscription.Id;
        }
        link.MaxioSubscriptionId = subscription.Id;
        link.LastKnownState = subscription.State;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        await _identityDbContext.SaveChangesAsync(cancellationToken);
    }

    private static MaxioSubscriptionLink? FindLinkForSubscription(
        IReadOnlyCollection<MaxioSubscriptionLink> links,
        MaxioSubscription subscription)
    {
        return links.FirstOrDefault(link =>
            (!string.IsNullOrWhiteSpace(subscription.Reference) && link.SubscriptionReference == subscription.Reference) ||
            (subscription.Id > 0 && link.MaxioSubscriptionId == subscription.Id));
    }

    private static void ResetLink(MaxioSubscriptionLink link)
    {
        link.SubscriptionReference = Guid.NewGuid().ToString("D");
        link.UniquenessToken = Guid.NewGuid().ToString("D");
        link.MaxioSubscriptionId = null;
        link.LastKnownState = null;
        link.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private void EnsureSubscriptionMatches(MaxioSubscription subscription, long customerId, MaxioProduct plan, IReadOnlyList<MaxioProduct> products)
    {
        var actualCustomerId = subscription.CustomerId ?? subscription.Customer?.Id;
        var productHandle = GetProductHandle(subscription, products);
        if ((actualCustomerId.HasValue && actualCustomerId.Value != customerId) ||
            (!string.IsNullOrWhiteSpace(productHandle) && !string.Equals(productHandle, plan.Handle, StringComparison.Ordinal)))
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.Conflict, "The existing Maxio subscription reference does not match this account and plan.");
        }
    }

    private static string? GetProductHandle(MaxioSubscription subscription, IReadOnlyList<MaxioProduct> products)
    {
        if (!string.IsNullOrWhiteSpace(subscription.ProductHandle))
        {
            return subscription.ProductHandle;
        }

        if (!string.IsNullOrWhiteSpace(subscription.Product?.Handle))
        {
            return subscription.Product.Handle;
        }

        var productId = subscription.ProductId ?? subscription.Product?.Id;
        return productId.HasValue
            ? products.FirstOrDefault(product => product.Id == productId.Value)?.Handle
            : null;
    }

    private static bool IsEndOfLife(string state)
    {
        return string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(state, "expired", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(state, "failed_to_create", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAmbiguousTransportFailure(Exception exception, CancellationToken cancellationToken)
    {
        return exception is HttpRequestException ||
               (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested) ||
               (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);
    }

    private static string GetCustomerReference(ApplicationUser user)
    {
        return CustomerReferencePrefix + user.Id;
    }

    private static SubscriptionPlanDto ToPlanDto(MaxioProduct product, string currency)
    {
        return new SubscriptionPlanDto
        {
            Handle = product.Handle,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents / 100m,
            Currency = currency,
            BillingInterval = product.Interval,
            BillingIntervalUnit = product.IntervalUnit
        };
    }

    private static SubscriptionDto ToSubscriptionDto(
        MaxioSubscription subscription,
        MaxioProduct? product,
        string currency,
        string productHandle)
    {
        var priceInCents = subscription.ProductPriceInCents > 0
            ? subscription.ProductPriceInCents
            : product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            PlanHandle = productHandle,
            PlanName = subscription.ProductName ?? subscription.Product?.Name ?? product?.Name ?? productHandle,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Currency = currency,
            BillingInterval = product?.Interval ?? 0,
            BillingIntervalUnit = product?.IntervalUnit ?? string.Empty,
            State = subscription.State,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.NextBillingAt ?? subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt
        };
    }

    private sealed record MaxioCatalog(string Currency, string PaymentCollectionMethod, IReadOnlyList<MaxioProduct> Products);
}

internal static class GuidUtility
{
    public static string StableGuid(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return new Guid(hash.AsSpan(0, 16)).ToString("D");
    }
}
