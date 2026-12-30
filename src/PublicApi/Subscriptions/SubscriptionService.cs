using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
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

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public record PageResult<T>(IReadOnlyList<T> Items, bool Truncated, bool PendingReconciliation = false);
public class BillingPendingException : Exception { }
public class InvalidPlanException : Exception { }
public class BillingRejectedException : Exception { }

public class SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext db, ILogger<SubscriptionService> logger)
{
    private const int PageSize = 200, MaxPages = 10;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public async Task<PageResult<PlanDto>> Plans(CancellationToken ct)
    {
        var items = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var result = await client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            { ProductFamilyId = "handle:" + settings.ProductFamilyHandle, Page = page, PerPage = PageSize }, cancellationToken: ct);
            items.AddRange(result.Where(x => x?.Product?.Handle != null && x.Product.ArchivedAt == null)
                .Select(x => new PlanDto(x.Product.Handle!, x.Product.Name, x.Product.PriceInCents, x.Product.Interval, x.Product.IntervalUnit?.Value)));
            if (result.Count < PageSize) return new(items, false);
        }
        return new(items, true);
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-c-" + user.Id;
    private static string SubscriptionReference(ApplicationUser user, string handle) => "eshop-s-" + user.Id + "-" + handle;

    private async Task<bool> Claim(string id, CancellationToken ct)
    {
        var claim = new BillingClaim { Id = id };
        db.BillingClaims.Add(claim);
        try { await db.SaveChangesAsync(ct); db.Entry(claim).State = EntityState.Detached; return true; }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await db.BillingClaims.AsNoTracking().AnyAsync(x => x.Id == id, ct)) return false;
            throw;
        }
    }

    private async Task Release(string id)
    {
        var claim = await db.BillingClaims.FindAsync(id);
        if (claim != null) { db.BillingClaims.Remove(claim); await db.SaveChangesAsync(); }
    }

    private async Task Complete(string id, int providerId)
    {
        var claim = await db.BillingClaims.FindAsync(id);
        if (claim != null)
        {
            claim.IsComplete = true;
            claim.ProviderId = providerId;
            await db.SaveChangesAsync();
            db.Entry(claim).State = EntityState.Detached;
        }
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try { return (await client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer; }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex is not ResponseDeserializationException) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try { return (await client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription; }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var ownsClaim = await Claim("customer:" + reference, ct);
        Customer? found;
        try { found = await FindCustomer(reference, ct); }
        catch { if (ownsClaim) await Release("customer:" + reference); throw; }
        if (found?.Id != null) { await Complete("customer:" + reference, found.Id.Value); return found; }
        if (!ownsClaim) throw new BillingPendingException();
        try
        {
            var created = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest { Body = new CreateCustomerRequest
            { Customer = new CreateCustomer { FirstName = user.UserName ?? "Shopper", LastName = "Customer", Email = user.Email!, Reference = reference } } }, NoRetry, ct);
            if (created.Customer.Id == null) throw new BillingPendingException();
            await Complete("customer:" + reference, created.Customer.Id.Value);
            return created.Customer;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var recovered = await FindCustomer(reference, recovery.Token);
            if (recovered?.Id != null) { await Complete("customer:" + reference, recovered.Id.Value); return recovered; }
            await Release("customer:" + reference);
            throw new BillingRejectedException();
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            logger.LogWarning("Customer creation outcome uncertain: {Category} status {Status}", ex.GetType().Name, (ex as ApiException)?.StatusCode);
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var recovered = await FindCustomer(reference, recovery.Token);
            if (recovered?.Id != null) { await Complete("customer:" + reference, recovered.Id.Value); return recovered; }
            throw new BillingPendingException();
        }
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 128) throw new InvalidPlanException();
        var plans = await Plans(ct);
        if (!plans.Items.Any(x => x.Handle == handle)) throw new InvalidPlanException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("The account needs an email address.");
        var customer = await EnsureCustomer(user, ct);
        var reference = SubscriptionReference(user, handle);
        var ownsClaim = await Claim("subscription:" + reference, ct);
        Subscription? existing;
        try { existing = await FindSubscription(reference, ct); }
        catch { if (ownsClaim) await Release("subscription:" + reference); throw; }
        if (existing?.Id != null) { await Complete("subscription:" + reference, existing.Id.Value); return Convert(existing); }
        if (existing != null) throw new BillingPendingException();
        if (!ownsClaim) throw new BillingPendingException();
        try
        {
            var created = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest
            { Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customer.Id, Reference = reference, PaymentCollectionMethod = CollectionMethod.Remittance } } }, NoRetry, ct);
            if (created.Subscription?.Id == null) throw new BillingPendingException();
            await Complete("subscription:" + reference, created.Subscription.Id.Value);
            return Convert(created.Subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var recovered = await FindSubscription(reference, recovery.Token);
            if (recovered?.Id != null) { await Complete("subscription:" + reference, recovered.Id.Value); return Convert(recovered); }
            await Release("subscription:" + reference);
            throw new BillingRejectedException();
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            logger.LogWarning("Subscription creation outcome uncertain: {Category} status {Status}", ex.GetType().Name, (ex as ApiException)?.StatusCode);
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var recovered = await FindSubscription(reference, recovery.Token);
            if (recovered?.Id != null) { await Complete("subscription:" + reference, recovered.Id.Value); return Convert(recovered); }
            throw new BillingPendingException();
        }
    }

    public async Task<PageResult<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(user), ct);
        var customerClaim = "customer:" + CustomerReference(user);
        var subscriptionPrefix = "subscription:eshop-s-" + user.Id + "-";
        var pending = await db.BillingClaims.AsNoTracking().AnyAsync(x => !x.IsComplete &&
            (x.Id == customerClaim || x.Id.StartsWith(subscriptionPrefix)), ct);
        if (customer?.Id == null) return new(Array.Empty<SubscriptionDto>(), false, pending);
        var items = new List<SubscriptionDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var result = await client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest { CustomerId = customer.Id, Page = page, PerPage = PageSize }, cancellationToken: ct);
            items.AddRange(result.Where(x => x?.Subscription != null).Select(x => Convert(x.Subscription!)));
            if (result.Count < PageSize) return new(items, false, pending);
        }
        return new(items, true, pending);
    }

    private static SubscriptionDto Convert(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);
}
