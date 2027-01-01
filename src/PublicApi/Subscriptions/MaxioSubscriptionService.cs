using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSubscriptionService
{
    private const int ProductPageSize = 200;
    private static readonly TimeSpan StaleOperationWindow = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SubscriptionLocks = new();

    private readonly MaxioBillingClient _maxio;
    private readonly AppIdentityDbContext _identityDb;
    private readonly MaxioOptions _options;

    public MaxioSubscriptionService(
        MaxioBillingClient maxio,
        AppIdentityDbContext identityDb,
        IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _identityDb = identityDb;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var (products, currency, _, _) = await GetConfiguredFamilyProductsAsync(cancellationToken);
        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => ToPlan(product, currency))
            .ToArray();
    }

    public async Task<SubscriptionPlanDto?> FindPlanAsync(string handle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            return null;
        }

        var (products, currency, _, _) = await GetConfiguredFamilyProductsAsync(cancellationToken);
        var product = products.FirstOrDefault(product =>
            product.ArchivedAt is null && string.Equals(product.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        return product is null ? null : ToPlan(product, currency);
    }

    public async Task<SubscriptionSummaryDto?> SubscribeAsync(ApplicationUser user, string productHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new InvalidOperationException("The authenticated eShop user must have an email address to subscribe.");
        }

        var (products, currency, isTestSite, relationshipInvoicingEnabled) = await GetConfiguredFamilyProductsAsync(cancellationToken);
        if (!isTestSite)
        {
            throw new InvalidOperationException("Subscription creation is enabled only for a Maxio sandbox site.");
        }
        var product = products.FirstOrDefault(product =>
            product.ArchivedAt is null && string.Equals(product.Handle, productHandle?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (product is null)
        {
            return null;
        }

        if (product.RequireCreditCard)
        {
            throw new SubscriptionPaymentMethodRequiredException();
        }

        var linkId = MakeLinkId(user.Id, product.Handle);
        var gate = SubscriptionLocks.GetOrAdd(linkId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await SubscribeWithinLockAsync(user, product, currency, relationshipInvoicingEnabled, linkId, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionSummaryDto>> ListMySubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customerReference = MakeCustomerReference(userId);
        var customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionSummaryDto>();
        }

        var (_, currency, _, _) = await GetConfiguredFamilyProductsAsync(cancellationToken);
        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Select(subscription => ToSummary(subscription, currency))
            .OrderByDescending(subscription => subscription.SubscriptionId)
            .ToArray();
    }

    private async Task<SubscriptionSummaryDto> SubscribeWithinLockAsync(
        ApplicationUser user,
        MaxioProduct product,
        string currency,
        bool relationshipInvoicingEnabled,
        string linkId,
        CancellationToken cancellationToken)
    {
        var customerReference = MakeCustomerReference(user.Id);
        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        var maxioReference = $"eshop-sub-{linkId}";
        var link = await _identityDb.MaxioSubscriptionLinks.SingleOrDefaultAsync(item => item.Id == linkId, cancellationToken);

        if (link?.MaxioSubscriptionId is int knownSubscriptionId)
        {
            try
            {
                var knownSubscription = await _maxio.GetSubscriptionAsync(knownSubscriptionId, cancellationToken);
                return ToSummary(knownSubscription, currency);
            }
            catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
            {
                // The local link can outlive a subscription removed in Maxio. Reconcile by reference below.
            }
        }

        var customerSubscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var existingSubscription = customerSubscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Reference, maxioReference, StringComparison.Ordinal));
        if (existingSubscription is not null)
        {
            await SaveLinkAsync(link, linkId, user.Id, product.Handle, maxioReference, existingSubscription.Id, cancellationToken);
            return ToSummary(existingSubscription, currency);
        }

        var now = DateTimeOffset.UtcNow;
        if (link is not null && now - link.LastAttemptAtUtc < StaleOperationWindow)
        {
            throw new SubscriptionInProgressException();
        }

        if (link is null)
        {
            link = new MaxioSubscriptionLink
            {
                Id = linkId,
                UserId = user.Id,
                ProductHandle = product.Handle,
                MaxioReference = maxioReference,
                CreatedAtUtc = now
            };
            _identityDb.MaxioSubscriptionLinks.Add(link);
        }

        link.LastAttemptAtUtc = now;
        link.MaxioSubscriptionId = null;
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _identityDb.Entry(link).State = EntityState.Detached;
            var concurrentLink = await _identityDb.MaxioSubscriptionLinks.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == linkId, cancellationToken);
            if (concurrentLink?.MaxioSubscriptionId is int concurrentSubscriptionId)
            {
                var concurrentSubscription = await _maxio.GetSubscriptionAsync(concurrentSubscriptionId, cancellationToken);
                return ToSummary(concurrentSubscription, currency);
            }

            throw new SubscriptionInProgressException();
        }

        MaxioSubscription createdSubscription;
        try
        {
            createdSubscription = await _maxio.CreateSubscriptionAsync(new MaxioSubscriptionCreateRequest
            {
                ProductHandle = product.Handle,
                CustomerReference = customerReference,
                Reference = maxioReference,
                PaymentCollectionMethod = relationshipInvoicingEnabled ? "remittance" : "invoice"
            }, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A retry after a lost response can reach the uniqueness check after Maxio already accepted the signup.
            customerSubscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            existingSubscription = customerSubscriptions.FirstOrDefault(subscription =>
                string.Equals(subscription.Reference, maxioReference, StringComparison.Ordinal));
            if (existingSubscription is null)
            {
                throw;
            }

            createdSubscription = existingSubscription;
        }

        link.MaxioSubscriptionId = createdSubscription.Id;
        await _identityDb.SaveChangesAsync(cancellationToken);
        return ToSummary(createdSubscription, currency);
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var identityLabel = (user.UserName ?? user.Email ?? "eshop-user").Trim();
        var firstName = identityLabel.Split('@', 2)[0];
        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShop";
        }

        try
        {
            return await _maxio.CreateCustomerAsync(new MaxioCustomerCreateRequest
            {
                FirstName = firstName,
                LastName = "Shopper",
                Email = user.Email!,
                Reference = reference
            }, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio enforces one customer for each reference. Resolve a concurrent create by reading that reference.
            customer = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    private async Task SaveLinkAsync(
        MaxioSubscriptionLink? link,
        string linkId,
        string userId,
        string productHandle,
        string maxioReference,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        if (link is null)
        {
            link = new MaxioSubscriptionLink
            {
                Id = linkId,
                UserId = userId,
                ProductHandle = productHandle,
                MaxioReference = maxioReference,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _identityDb.MaxioSubscriptionLinks.Add(link);
        }

        link.MaxioSubscriptionId = subscriptionId;
        link.LastAttemptAtUtc = DateTimeOffset.UtcNow;
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The external subscription is already authoritative; a competing request may have persisted the same link.
            _identityDb.Entry(link).State = EntityState.Detached;
        }
    }

    private async Task<(IReadOnlyList<MaxioProduct> Products, string Currency, bool IsTestSite, bool RelationshipInvoicingEnabled)> GetConfiguredFamilyProductsAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ApiKey and Maxio:ProductFamilyHandle must be configured.");
        }

        var familyHandle = _options.ProductFamilyHandle.Trim();
        var families = await _maxio.ListProductFamiliesAsync(cancellationToken);
        var family = families.FirstOrDefault(candidate => string.Equals(candidate.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));
        if (family is null)
        {
            throw new InvalidOperationException("The configured Maxio product family could not be found.");
        }

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= 100; page++)
        {
            var batch = await _maxio.ListProductsAsync(family.Id, page, ProductPageSize, cancellationToken);
            products.AddRange(batch);
            if (batch.Count < ProductPageSize)
            {
                break;
            }
        }

        var site = await _maxio.GetSiteAsync(cancellationToken);
        var currency = site.Site?.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new InvalidOperationException("Maxio did not return the site currency.");
        }

        return (products, currency, site.Site?.Test == true, site.Site?.RelationshipInvoicingEnabled == true);
    }

    private static SubscriptionPlanDto ToPlan(MaxioProduct product, string currency) => new()
    {
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        Price = product.PriceInCents / 100m,
        Currency = currency,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static SubscriptionSummaryDto ToSummary(MaxioSubscription subscription, string currency)
    {
        var product = subscription.Product;
        var billingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt;
        return new SubscriptionSummaryDto
        {
            SubscriptionId = subscription.Id,
            PlanHandle = product?.Handle,
            PlanName = product?.Name ?? "Subscription",
            Price = subscription.ProductPriceInCents / 100m,
            Currency = currency,
            Interval = product?.Interval,
            IntervalUnit = product?.IntervalUnit,
            State = subscription.State,
            NextBillingAt = DateTimeOffset.TryParse(billingDate, out var parsedDate) ? parsedDate : null
        };
    }

    private static string MakeCustomerReference(string userId) => $"eshop-user-{userId}";

    private static string MakeLinkId(string userId, string productHandle)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}\n{productHandle.ToUpperInvariant()}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

public sealed class SubscriptionPlanDto
{
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public decimal Price { get; init; }
    public string Currency { get; init; } = string.Empty;
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public bool RequiresPaymentMethod { get; init; }
}

public sealed class SubscriptionSummaryDto
{
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
    public string PlanName { get; init; } = string.Empty;
    public decimal Price { get; init; }
    public string Currency { get; init; } = string.Empty;
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; init; }
}

public sealed class SubscriptionInProgressException : Exception
{
}

public sealed class SubscriptionPaymentMethodRequiredException : Exception
{
}
