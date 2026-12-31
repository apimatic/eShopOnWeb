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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public record PagedResult<T>(IReadOnlyList<T> Items, bool Truncated);
public sealed class BillingPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }

public class SubscriptionBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 100;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;

    public SubscriptionBillingService(MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext db)
        => (_client, _settings, _db) = (client, settings, db);

    private static CancellationTokenSource Budget(CancellationToken token)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        source.CancelAfter(TimeSpan.FromSeconds(15));
        return source;
    }

    public async Task<PagedResult<PlanDto>> Plans(CancellationToken token)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            using var budget = Budget(token);
            var products = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = PageSize, IncludeArchived = false
            }, cancellationToken: budget.Token);
            plans.AddRange(products.Select(x => x.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new PlanDto(p.Handle!, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value)));
            if (products.Count < PageSize) return new(plans, false);
        }
        return new(plans, true);
    }

    private static string Key(string kind, string userId, string? handle = null)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(kind + "\n" + userId + "\n" + handle))).ToLowerInvariant();
    private static string Reference(string kind, string key) => "eshop-" + kind + "-" + key;
    private string ClaimKey(string key) => Key("claim", key, string.IsNullOrWhiteSpace(_settings.Subdomain) ? _settings.BaseUrl : _settings.Subdomain);

    // Claims are saved before making a provider write and survive process failure on SQL Server.
    private async Task<bool> Claim(string id, CancellationToken token)
    {
        var claim = new BillingClaim { Id = id };
        _db.BillingClaims.Add(claim);
        try { await _db.SaveChangesAsync(token); return true; }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(x => x.Id == id, token)) return false;
            throw;
        }
        catch (ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(x => x.Id == id, token)) return false;
            throw;
        }
    }

    private async Task Release(string id, CancellationToken token)
    {
        var claim = await _db.BillingClaims.FindAsync(new object[] { id }, token);
        if (claim != null) { _db.BillingClaims.Remove(claim); await _db.SaveChangesAsync(token); }
    }

    private async Task Record(string id, int? providerId)
    {
        if (providerId == null) throw new BillingPendingException();
        var claim = await _db.BillingClaims.FindAsync(new object[] { id }, CancellationToken.None);
        if (claim != null && claim.ProviderId != providerId)
        {
            claim.ProviderId = providerId;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken token)
    {
        using var budget = Budget(token);
        try { return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: budget.Token)).Customer; }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken token)
    {
        using var budget = Budget(token);
        try { return (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: budget.Token)).Subscription; }
        catch (ApiException<FindSubscriptionError> e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken token)
    {
        var referenceKey = Key("customer", user.Id);
        var key = ClaimKey(referenceKey);
        var reference = Reference("customer", referenceKey);
        var existing = await FindCustomer(reference, token);
        if (existing != null) { await Record(key, existing.Id); return existing; }
        if (!await Claim(key, token))
        {
            existing = await FindCustomer(reference, token) ?? throw new BillingPendingException();
            await Record(key, existing.Id);
            return existing;
        }
        // Another system may have populated the stable reference before our claim.
        existing = await FindCustomer(reference, token);
        if (existing != null) { await Record(key, existing.Id); return existing; }
        if (string.IsNullOrWhiteSpace(user.Email)) { await Release(key, token); throw new InvalidOperationException("The account has no email address."); }
        try
        {
            using var budget = Budget(token);
            var created = (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = user.Email, LastName = "Customer", Email = user.Email, Reference = reference } }
            }, NoRetry, budget.Token)).Customer;
            await Record(key, created.Id);
            return created;
        }
        catch (ApiException<CreateCustomerError> e) when ((int)e.StatusCode >= 400 && (int)e.StatusCode < 500 && e.StatusCode != HttpStatusCode.RequestTimeout && (int)e.StatusCode != 429)
        {
            await Release(key, CancellationToken.None);
            throw;
        }
        catch (Exception e) when (e is SdkException or OperationCanceledException)
        {
            var recovered = await FindCustomer(reference, CancellationToken.None) ?? throw new BillingPendingException();
            await Record(key, recovered.Id);
            return recovered;
        }
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken token)
    {
        var plans = await Plans(token);
        if (plans.Truncated) throw new BillingPendingException();
        if (!plans.Items.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) throw new InvalidPlanException();
        var customer = await EnsureCustomer(user, token);
        if (customer.Id == null) throw new BillingPendingException();
        var referenceKey = Key("subscription", user.Id, handle);
        var key = ClaimKey(referenceKey);
        var reference = Reference("subscription", referenceKey);
        var existing = await FindSubscription(reference, token);
        if (existing != null) { var confirmed = CheckSubscription(existing, customer.Id.Value, handle); await Record(key, existing.Id); return confirmed; }
        if (!await Claim(key, token))
        {
            existing = await FindSubscription(reference, token) ?? throw new BillingPendingException();
            var confirmed = CheckSubscription(existing, customer.Id.Value, handle);
            await Record(key, existing.Id);
            return confirmed;
        }
        existing = await FindSubscription(reference, token);
        if (existing != null) { await Record(key, existing.Id); return CheckSubscription(existing, customer.Id.Value, handle); }
        try
        {
            using var budget = Budget(token);
            var result = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { CustomerId = customer.Id, ProductHandle = handle, Reference = reference, PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance } }
            }, NoRetry, budget.Token);
            var created = result.Subscription ?? throw new BillingPendingException();
            var confirmed = CheckSubscription(created, customer.Id.Value, handle);
            await Record(key, created.Id);
            return confirmed;
        }
        catch (ApiException<CreateSubscriptionError> e) when ((int)e.StatusCode >= 400 && (int)e.StatusCode < 500 && e.StatusCode != HttpStatusCode.RequestTimeout && (int)e.StatusCode != 429)
        {
            await Release(key, CancellationToken.None);
            throw;
        }
        catch (Exception e) when (e is SdkException or OperationCanceledException)
        {
            var recovered = await FindSubscription(reference, CancellationToken.None) ?? throw new BillingPendingException();
            var confirmed = CheckSubscription(recovered, customer.Id.Value, handle);
            await Record(key, recovered.Id);
            return confirmed;
        }
    }

    public async Task<PagedResult<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken token)
    {
        var customer = await FindCustomer(Reference("customer", Key("customer", user.Id)), token);
        if (customer?.Id == null)
        {
            var key = ClaimKey(Key("customer", user.Id));
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(x => x.Id == key, token)) throw new BillingPendingException();
            return new(Array.Empty<SubscriptionDto>(), false);
        }
        var items = new List<SubscriptionDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            using var budget = Budget(token);
            var rows = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest { CustomerId = customer.Id, Page = page, PerPage = PageSize }, cancellationToken: budget.Token);
            items.AddRange(rows.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)));
            if (rows.Count < PageSize) return new(items, false);
        }
        return new(items, true);
    }

    private static SubscriptionDto ToDto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);
    private static SubscriptionDto CheckSubscription(Subscription subscription, int customerId, string handle)
    {
        if (subscription.Id == null || subscription.Customer?.Id != customerId || subscription.Product?.Handle != handle) throw new BillingPendingException();
        return ToDto(subscription);
    }
}
