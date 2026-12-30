using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record PlansResult(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);

public sealed class BillingPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }
public sealed class MissingCustomerEmailException : Exception { }

public sealed class SubscriptionBillingService
{
    private const int PageSize = 200;
    private const int PageLimit = 20;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingConfiguration _settings;
    private readonly AppIdentityDbContext _db;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(MaxioAdvancedBillingClient client, BillingConfiguration settings, AppIdentityDbContext db, ILogger<SubscriptionBillingService> logger)
        => (_client, _settings, _db, _logger) = (client, settings, db, logger);

    private static string Reference(string kind, string value) =>
        $"eshop-{kind}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()}";
    private string SiteIdentity => string.IsNullOrWhiteSpace(_settings.BaseUrl) ? _settings.Subdomain : _settings.BaseUrl;
    private string CustomerReference(ApplicationUser user) => Reference("customer", SiteIdentity + "\n" + user.Id);
    private string SubscriptionReference(ApplicationUser user, string plan) => Reference("subscription", SiteIdentity + "\n" + user.Id + "\n" + plan);

    public async Task<PlansResult> GetPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= PageLimit; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = PageSize, IncludeArchived = false
            }, cancellationToken: ct);
            plans.AddRange(products.Select(x => x.Product).Where(x => x.ArchivedAt == null && !string.IsNullOrWhiteSpace(x.Handle))
                .Select(x => new PlanDto(x.Handle!, x.Name, x.PriceInCents, x.Interval, x.IntervalUnit?.Value)));
            if (products.Count < PageSize) return new(plans, false);
        }
        return new(plans, true);
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var offered = await GetPlans(ct);
        if (!offered.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
        {
            if (offered.Truncated) throw new BillingPendingException();
            throw new InvalidPlanException();
        }
        var customer = await EnsureCustomer(user, ct);
        var reference = SubscriptionReference(user, handle);
        var (claim, acquired) = await Claim(reference, ct);
        Subscription? existing;
        try { existing = await FindSubscription(reference, ct); }
        catch { if (acquired) await ReleaseClaim(claim); throw; }
        if (existing != null)
        {
            await Record(claim, existing.Id, ct);
            return ToDto(existing);
        }
        if (!acquired) throw new BillingPendingException();

        try
        {
            var result = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription
                {
                    ProductHandle = handle, CustomerId = customer.Id, Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }}
            }, NoRetry, ct);
            var subscription = result.Subscription ?? throw new InvalidOperationException("Provider returned no subscription.");
            await Record(claim, subscription.Id, ct);
            return ToDto(subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (DefinitelyRefused(ex.StatusCode))
        {
            await ReleaseClaim(claim);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Subscription write could not be confirmed ({ExceptionType}); reconciling.", ex.GetType().Name);
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var reconciled = await FindSubscription(reference, recovery.Token);
            if (reconciled != null)
            {
                await Record(claim, reconciled.Id, recovery.Token);
                return ToDto(reconciled);
            }
            throw new BillingPendingException();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> MySubscriptions(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(user), ct);
        if (customer == null)
        {
            if (await _db.BillingClaims.AnyAsync(x => x.Key == CustomerReference(user), ct)) throw new BillingPendingException();
            return Array.Empty<SubscriptionDto>();
        }
        if (customer.Id == null) throw new InvalidOperationException("Provider returned no customer ID.");
        var result = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: ct);
        return result.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)).ToArray();
    }

    public async Task<string?> ReconcilePending(string? after, CancellationToken ct)
    {
        var query = _db.BillingClaims.Where(x => x.ProviderId == null);
        if (after != null) query = query.Where(x => string.Compare(x.Key, after) > 0);
        var claims = await query.OrderBy(x => x.Key).Take(10).ToListAsync(ct);
        string? last = null;
        foreach (var claim in claims)
        {
            last = claim.Key;
            try
            {
                int? id = claim.Key.StartsWith("eshop-customer-", StringComparison.Ordinal)
                    ? (await FindCustomer(claim.Key, ct))?.Id
                    : claim.Key.StartsWith("eshop-subscription-", StringComparison.Ordinal)
                        ? (await FindSubscription(claim.Key, ct))?.Id : null;
                if (id != null) await Record(claim, id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return last; }
            catch (Exception ex) { _logger.LogWarning("Billing reconciliation failed ({ExceptionType}).", ex.GetType().Name); }
        }
        return claims.Count == 10 ? last : null;
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email)) throw new MissingCustomerEmailException();
        var reference = CustomerReference(user);
        var (claim, acquired) = await Claim(reference, ct);
        Customer? existing;
        try { existing = await FindCustomer(reference, ct); }
        catch { if (acquired) await ReleaseClaim(claim); throw; }
        if (existing != null)
        {
            if (existing.Id == null) throw new InvalidOperationException("Provider returned no customer ID.");
            await Record(claim, existing.Id, ct);
            return existing;
        }
        if (!acquired) throw new BillingPendingException();
        try
        {
            var result = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer
                {
                    FirstName = user.UserName ?? "Shopper", LastName = "Customer", Email = user.Email, Reference = reference
                }}
            }, NoRetry, ct);
            if (result.Customer.Id == null) throw new InvalidOperationException("Provider returned no customer ID.");
            await Record(claim, result.Customer.Id, ct);
            return result.Customer;
        }
        catch (ApiException<CreateCustomerError> ex) when (DefinitelyRefused(ex.StatusCode))
        {
            await ReleaseClaim(claim);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Customer write could not be confirmed ({ExceptionType}); reconciling.", ex.GetType().Name);
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var reconciled = await FindCustomer(reference, recovery.Token);
            if (reconciled?.Id != null)
            {
                await Record(claim, reconciled.Id, recovery.Token);
                return reconciled;
            }
            throw new BillingPendingException();
        }
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try { return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try { return (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription; }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<(BillingClaim Claim, bool Acquired)> Claim(string key, CancellationToken ct)
    {
        var claim = new BillingClaim { Key = key };
        _db.BillingClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); return (claim, true); }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var prior = await _db.BillingClaims.FindAsync(new object[] { key }, ct);
            if (prior == null) throw;
            return (prior, false);
        }
    }

    private async Task Record(BillingClaim claim, int? id, CancellationToken ct)
    {
        if (id == null) throw new InvalidOperationException("Provider returned no ID.");
        claim.ProviderId = id;
        await _db.SaveChangesAsync(ct);
    }

    private static bool DefinitelyRefused(HttpStatusCode status) => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;

    // Safe before a write or after a definitive provider refusal.
    private async Task ReleaseClaim(BillingClaim claim)
    {
        _db.BillingClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static SubscriptionDto ToDto(Subscription sub) => new(sub.Id, sub.Product?.Handle, sub.Product?.Name,
        sub.ProductPriceInCents, sub.Currency, sub.State?.Value, sub.CurrentPeriodEndsAt);
}
