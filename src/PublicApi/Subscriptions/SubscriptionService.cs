using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record PlanList(IReadOnlyList<PlanDto> Plans, string? Currency, bool Truncated);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public sealed class BillingConflictException : Exception { public BillingConflictException() : base("A billing request is still being resolved. Try again later.") { } }
public sealed class InvalidPlanException : Exception { }

public class SubscriptionService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private static readonly RequestOptions NoRetries = new() { MaxRetries = 0 };
    private const int PageSize = 200;
    private const int MaxPages = 20;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext db)
        => (_client, _settings, _db) = (client, settings, db);

    public async Task<PlanList> Plans(CancellationToken ct)
    {
        var currency = (await _client.Sites.ReadSite(cancellationToken: ct)).Site.Currency;
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize, IncludeArchived = false }, cancellationToken: ct);
            plans.AddRange(products.Select(x => x.Product)
                .Where(p => p.ArchivedAt == null && p.ProductFamily?.Handle == _settings.ProductFamilyHandle && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new PlanDto(p.Handle!, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value)));
            if (products.Count < PageSize) return new PlanList(plans, currency, false);
        }
        return new PlanList(plans, currency, true);
    }

    private static string CustomerReference(ApplicationUser user) => $"eshop-user-{user.Id}";
    private static string SubscriptionReference(ApplicationUser user, string handle) => $"eshop-sub-{user.Id}-{handle}";
    private string ClaimKey(string kind, string reference) => $"{_settings.Subdomain}:{kind}:{reference}";

    private async Task<bool> Claim(string key, CancellationToken ct)
    {
        var claim = new BillingClaim { Key = key };
        try
        {
            _db.BillingClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            _db.Entry(claim).State = EntityState.Detached;
            return true;
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(x => x.Key == key, ct)) return false;
            throw;
        }
        catch (ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(x => x.Key == key, ct)) return false;
            throw;
        }
    }

    private async Task Complete(string key, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.FindAsync(new object[] { key }, ct);
        if (claim != null) { claim.Completed = true; await _db.SaveChangesAsync(ct); _db.Entry(claim).State = EntityState.Detached; }
    }

    private async Task Release(string key, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.FindAsync(new object[] { key }, ct);
        if (claim != null) { _db.BillingClaims.Remove(claim); await _db.SaveChangesAsync(ct); }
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

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var customer = await FindCustomer(reference, ct);
        if (customer != null) return customer;
        var key = ClaimKey("customer", reference);
        if (!await Claim(key, ct)) return await FindCustomer(reference, ct) ?? throw new BillingConflictException();
        try
        {
            customer = (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = "eShop", LastName = "Shopper", Email = user.Email!, Reference = reference } }
            }, NoRetries, ct)).Customer;
            await Complete(key, ct);
            return customer;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await Release(key, CancellationToken.None);
            throw;
        }
        catch
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            return await FindCustomer(reference, recovery.Token) ?? throw new BillingConflictException();
        }
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await Plans(ct);
        if (plans.Truncated) throw new BillingConflictException();
        if (!plans.Plans.Any(p => p.Handle == handle)) throw new InvalidPlanException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("The account must have an email address.");
        var customer = await EnsureCustomer(user, ct);
        if (customer.Id == null) throw new InvalidOperationException("Billing customer has no identifier.");
        var reference = SubscriptionReference(user, handle);
        var existing = await FindSubscription(reference, ct);
        if (existing != null) return ToDto(existing);
        var key = ClaimKey("subscription", reference);
        if (key.Length > 400) throw new InvalidPlanException();
        if (!await Claim(key, ct)) return ToDto(await FindSubscription(reference, ct) ?? throw new BillingConflictException());
        try
        {
            var subscription = (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { CustomerId = customer.Id, ProductHandle = handle, Reference = reference, PaymentCollectionMethod = CollectionMethod.Remittance } }
            }, NoRetries, ct)).Subscription ?? throw new InvalidOperationException("Billing provider returned an empty subscription.");
            await Complete(key, ct);
            return ToDto(subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await Release(key, CancellationToken.None);
            throw;
        }
        catch
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            return ToDto(await FindSubscription(reference, recovery.Token) ?? throw new BillingConflictException());
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(user), ct);
        if (customer?.Id == null) return Array.Empty<SubscriptionDto>();
        var subscriptions = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: ct);
        return subscriptions.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)).ToList();
    }

    private static SubscriptionDto ToDto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State?.Value, s.CurrentPeriodEndsAt);
}
