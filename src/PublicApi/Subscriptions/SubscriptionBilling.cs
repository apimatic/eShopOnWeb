using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string? Handle, string? Name, long? PriceInCents, string? Currency, int? Interval, string? IntervalUnit);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Incomplete);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public sealed class BillingPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }
public sealed class BillingProfileException : Exception { }

public sealed class SubscriptionBilling
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly ILogger<SubscriptionBilling> _logger;

    public SubscriptionBilling(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext db, ILogger<SubscriptionBilling> logger)
        => (_client, _settings, _db, _logger) = (client, settings, db, logger);

    public async Task<PlanListDto> Plans(CancellationToken ct) => (await ReadPlans(ct)).Plans;

    private async Task<(PlanListDto Plans, bool? RelationshipInvoicing)> ReadPlans(CancellationToken ct)
    {
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var plans = new List<PlanDto>();
        const int size = 200;
        for (var page = 1; page <= 100; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = size, IncludeArchived = false
            }, cancellationToken: ct);
            plans.AddRange(products.Select(x => x.Product).Where(x => x.ArchivedAt == null && !string.IsNullOrEmpty(x.Handle))
                .Select(x => new PlanDto(x.Handle, x.Name, x.PriceInCents, site.Currency, x.Interval, x.IntervalUnit?.Value)));
            if (products.Count < size) return (new(plans, false), site.RelationshipInvoicingEnabled);
        }
        return (new(plans, true), site.RelationshipInvoicingEnabled);
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var (plans, relationshipInvoicing) = await ReadPlans(ct);
        if (plans.Incomplete || !plans.Plans.Any(x => string.Equals(x.Handle, handle, StringComparison.Ordinal))) throw new InvalidPlanException();
        if (!relationshipInvoicing.HasValue) throw new InvalidOperationException("Provider did not report its billing architecture.");
        var customer = await EnsureCustomer(user, ct);
        var key = ClaimKey("subscription", user, handle);
        var (claim, acquired) = await Claim(key, ct);
        if (!acquired)
        {
            var existing = await FindSubscription(claim.Reference, ct);
            if (existing == null) throw new BillingPendingException();
            var mapped = MapOwned(existing, customer.Id);
            await Resolve(claim, ct);
            return mapped;
        }
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription
                {
                    ProductHandle = handle, CustomerId = customer.Id, Reference = claim.Reference,
                    PaymentCollectionMethod = relationshipInvoicing.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice
                } }
            }, cancellationToken: ct);
            var mapped = MapOwned(response.Subscription ?? throw new BillingPendingException(), customer.Id);
            await Resolve(claim, ct);
            return mapped;
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException || ex is BillingPendingException)
        {
            _logger.LogWarning("Subscription create response uncertain or rejected ({ErrorType}); reconciling by reference", ex.GetType().Name);
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var found = await FindSubscription(claim.Reference, recovery.Token);
            if (found != null)
            {
                var mapped = MapOwned(found, customer.Id);
                await Resolve(claim, recovery.Token);
                return mapped;
            }
            if (ex is ApiException<CreateSubscriptionError> api && api.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                await Release(claim, recovery.Token);
                throw;
            }
            throw new BillingPendingException();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(user), ct);
        if (customer?.Id is not int id) return Array.Empty<SubscriptionDto>();
        var result = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = id }, cancellationToken: ct);
        return result.Where(x => x.Subscription != null).Select(x => Map(x.Subscription!)).ToArray();
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var existing = await FindCustomer(reference, ct);
        if (existing?.Id != null) return existing;
        if (string.IsNullOrWhiteSpace(user.Email)) throw new BillingProfileException();
        var (claim, acquired) = await Claim(ClaimKey("customer", user), ct, reference);
        if (!acquired)
        {
            existing = await FindCustomer(reference, ct);
            return existing?.Id != null ? existing : throw new BillingPendingException();
        }
        try
        {
            var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer
                {
                    FirstName = "eShop", LastName = "Customer", Email = user.Email, Reference = reference
                } }
            }, cancellationToken: ct);
            if (response.Customer.Id == null) throw new BillingPendingException();
            await Resolve(claim, ct);
            return response.Customer;
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException || ex is BillingPendingException)
        {
            _logger.LogWarning("Customer create response uncertain or rejected ({ErrorType}); reconciling by reference", ex.GetType().Name);
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var found = await FindCustomer(reference, recovery.Token);
            if (found?.Id != null) { await Resolve(claim, recovery.Token); return found; }
            if (ex is ApiException<CreateCustomerError> api && api.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                await Release(claim, recovery.Token);
                throw;
            }
            throw new BillingPendingException();
        }
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-customer-" + user.Id;

    private string ClaimKey(string kind, ApplicationUser user, string? handle = null)
    {
        static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        return kind + ":" + Digest(_settings.Subdomain.ToLowerInvariant() + "\0" + user.Id) + (handle == null ? "" : ":" + Digest(handle));
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var customer = (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
            if (!string.Equals(customer.Reference, reference, StringComparison.Ordinal)) throw new InvalidOperationException("Provider customer reference mismatch.");
            return customer;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try { return (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription; }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<(BillingClaim Claim, bool Acquired)> Claim(string key, CancellationToken ct, string? reference = null)
    {
        var old = await _db.BillingClaims.FindAsync(new object[] { key }, ct);
        if (old != null) return (old, false);
        var claim = new BillingClaim { Key = key, Reference = reference ?? "eshop-sub-" + Guid.NewGuid().ToString("N") };
        _db.BillingClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); return (claim, true); }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var winner = await _db.BillingClaims.FindAsync(new object[] { key }, ct);
            if (winner == null) throw;
            return (winner, false);
        }
    }

    private async Task Release(BillingClaim claim, CancellationToken ct)
    {
        _db.BillingClaims.Remove(claim);
        await _db.SaveChangesAsync(ct);
    }

    private async Task Resolve(BillingClaim claim, CancellationToken ct)
    {
        claim.ResolvedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    public async Task ReconcilePending(CancellationToken ct)
    {
        var claims = await _db.BillingClaims.Where(x => x.ResolvedAt == null)
            .OrderBy(x => x.CheckedAt).Take(100).ToListAsync(ct);
        foreach (var claim in claims)
        {
            try
            {
                var found = claim.Key.StartsWith("customer:", StringComparison.Ordinal)
                    ? (await FindCustomer(claim.Reference, ct))?.Id != null
                    : (await FindSubscription(claim.Reference, ct))?.Id != null;
                claim.CheckedAt = DateTimeOffset.UtcNow;
                if (found) claim.ResolvedAt = claim.CheckedAt;
                await _db.SaveChangesAsync(ct);
            }
            catch (SdkException ex)
            {
                _logger.LogWarning("Maxio reconciliation failed: {ErrorType}", ex.GetType().Name);
                break;
            }
        }
    }

    private static SubscriptionDto MapOwned(Subscription subscription, int? customerId)
    {
        if (subscription.Customer?.Id != customerId || customerId == null) throw new InvalidOperationException("Provider subscription ownership mismatch.");
        return Map(subscription);
    }
    private static SubscriptionDto Map(Subscription x) => new(x.Id, x.Product?.Handle, x.Product?.Name,
        x.ProductPriceInCents, x.Currency, x.State?.Value, x.NextAssessmentAt ?? x.CurrentPeriodEndsAt);
}
