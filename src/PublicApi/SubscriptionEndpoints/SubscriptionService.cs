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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record PlanDto(string? Handle, string? Name, long? PriceInCents, string? Currency, int? Interval, string? IntervalUnit);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingAt, string? PaymentCollectionMethod);
public record PageResult<T>(IReadOnlyList<T> Items, bool Truncated);
public class BillingPendingException : Exception { }
public class InvalidPlanException : Exception { }
public class BillingCatalogIncompleteException : Exception { }

public class SubscriptionService(MaxioAdvancedBillingClient client, CatalogContext db, IConfiguration config)
{
    private const int PageSize = 200;
    private const int PageLimit = 10;
    private static readonly RequestOptions NoRetries = new() { MaxRetries = 0 };
    private readonly string _family = config["Maxio:ProductFamilyHandle"]!;

    public async Task<PageResult<PlanDto>> Plans(CancellationToken ct)
    {
        var products = await Products(ct);
        var site = await client.Sites.ReadSite(cancellationToken: ct);
        return new(products.Items.Select(p => new PlanDto(p.Handle, p.Name, p.PriceInCents, site.Site.Currency, p.Interval, p.IntervalUnit?.Value)).ToList(), products.Truncated);
    }

    private async Task<PageResult<Product>> Products(CancellationToken ct)
    {
        var items = new List<Product>();
        for (int page = 1; page <= PageLimit; page++)
        {
            var result = await client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _family, Page = page, PerPage = PageSize
            }, cancellationToken: ct);
            items.AddRange(result.Select(x => x.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle)));
            if (result.Count < PageSize) return new(items, false);
        }
        return new(items, true);
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await Products(ct);
        // A truncated list cannot establish the complete offering boundary safely.
        if (plans.Truncated) throw new BillingCatalogIncompleteException();
        if (!plans.Items.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) throw new InvalidPlanException();
        var customer = await EnsureCustomer(user, ct);
        var customerId = customer.Id ?? throw new InvalidOperationException("The billing customer has no ID.");
        var relationshipInvoicing = (await client.Sites.ReadSite(cancellationToken: ct)).Site.RelationshipInvoicingEnabled
            ?? throw new InvalidOperationException("The billing site did not report its invoicing architecture.");
        var reference = SubscriptionReference(user.Id, handle);
        var claim = "subscription:" + reference;
        var existing = await FindSubscription(reference, ct);
        if (existing != null) { var dto = OwnedSubscription(existing, customerId); await MarkCompleted(claim, existing.Id); return dto; }

        if (!await TryClaim(claim, ct))
        {
            existing = await FindSubscription(reference, ct);
            if (existing != null) { var dto = OwnedSubscription(existing, customerId); await MarkCompleted(claim, existing.Id); return dto; }
            throw new BillingPendingException();
        }
        // A prior process may have written to Maxio before local in-memory state was lost.
        existing = await FindSubscription(reference, ct);
        if (existing != null) { var dto = OwnedSubscription(existing, customerId); await MarkCompleted(claim, existing.Id); return dto; }
        try
        {
            var result = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customerId, Reference = reference, PaymentCollectionMethod = relationshipInvoicing ? CollectionMethod.Remittance : CollectionMethod.Invoice } }
            }, NoRetries, ct);
            var created = result.Subscription ?? throw new InvalidOperationException("The billing response had no subscription.");
            var dto = OwnedSubscription(created, customerId);
            await MarkCompleted(claim, created.Id);
            return dto;
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await ReleaseClaim(claim);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidOperationException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var recovered = await FindSubscription(reference, recovery.Token);
            if (recovered != null) { var dto = OwnedSubscription(recovered, customerId); await MarkCompleted(claim, recovered.Id); return dto; }
            throw new BillingPendingException();
        }
    }

    public async Task<PageResult<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(user.Id), ct);
        if (customer == null) return new(new List<SubscriptionDto>(), false);
        var id = customer.Id ?? throw new InvalidOperationException("The billing customer has no ID.");
        var items = new List<SubscriptionDto>();
        for (int page = 1; page <= PageLimit; page++)
        {
            var result = await client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest { CustomerId = id, Page = page, PerPage = PageSize }, cancellationToken: ct);
            items.AddRange(result.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)));
            if (result.Count < PageSize) return new(items, false);
        }
        return new(items, true);
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        var claim = "customer:" + reference;
        var customer = await FindCustomer(reference, ct);
        if (customer != null) { await MarkCompleted(claim, customer.Id); return customer; }
        if (!await TryClaim(claim, ct))
        {
            customer = await FindCustomer(reference, ct);
            if (customer == null) throw new BillingPendingException();
            await MarkCompleted(claim, customer.Id);
            return customer;
        }
        customer = await FindCustomer(reference, ct);
        if (customer != null) { await MarkCompleted(claim, customer.Id); return customer; }
        if (string.IsNullOrWhiteSpace(user.Email)) { await ReleaseClaim(claim); throw new InvalidOperationException("An email address is required to subscribe."); }
        try
        {
            var result = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = user.Email.Split('@')[0], LastName = "Customer", Email = user.Email, Reference = reference } }
            }, NoRetries, ct);
            await MarkCompleted(claim, result.Customer.Id);
            return result.Customer;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await ReleaseClaim(claim);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            customer = await FindCustomer(reference, recovery.Token);
            if (customer == null) throw new BillingPendingException();
            await MarkCompleted(claim, customer.Id);
            return customer;
        }
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try { return (await client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try { return (await client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription; }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<bool> TryClaim(string id, CancellationToken ct)
    {
        var claim = new BillingClaim { Id = id };
        try { db.BillingClaims.Add(claim); await db.SaveChangesAsync(ct); return true; }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await db.BillingClaims.AsNoTracking().AnyAsync(x => x.Id == id, ct)) return false;
            throw;
        }
    }

    private async Task ReleaseClaim(string id)
    {
        var claim = await db.BillingClaims.FindAsync(id);
        if (claim != null) { db.BillingClaims.Remove(claim); await db.SaveChangesAsync(); }
    }

    private async Task MarkCompleted(string id, int? providerId)
    {
        if (providerId == null) throw new InvalidOperationException("The billing provider returned no identifier.");
        var claim = await db.BillingClaims.FindAsync(id);
        if (claim != null) { claim.ProviderId = providerId; await db.SaveChangesAsync(); }
    }

    private static string CustomerReference(string userId) => "eshop-c-" + userId;
    private static string SubscriptionReference(string userId, string handle) => "eshop-s-" + userId + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(handle))).ToLowerInvariant();
    private static SubscriptionDto OwnedSubscription(Subscription subscription, int customerId)
    {
        if (subscription.Customer?.Id != customerId) throw new InvalidOperationException("The billing subscription belongs to another customer.");
        return ToDto(subscription);
    }
    private static SubscriptionDto ToDto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State?.Value, s.CurrentPeriodEndsAt, s.PaymentCollectionMethod?.Value);
}
