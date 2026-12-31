using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public record PagedResult<T>(IReadOnlyList<T> Items, bool Truncated);
public sealed class BillingPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }
public sealed class IncompleteCatalogException : Exception { }
public sealed class InvalidBillingAccountException : Exception { }

public sealed class SubscriptionBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 100;
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;

    public SubscriptionBillingService(MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext db)
        => (_client, _settings, _db) = (client, settings, db);

    private static async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        return await call(budget.Token);
    }

    public async Task<PagedResult<PlanDto>> Plans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var results = await Call(t => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            { ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = PageSize }, cancellationToken: t), ct);
            plans.AddRange(results.Select(x => x.Product).Where(x => x.ArchivedAt == null && !string.IsNullOrWhiteSpace(x.Handle))
                .Select(x => new PlanDto(x.Handle, x.Name, x.PriceInCents, x.Interval, x.IntervalUnit?.Value)));
            if (results.Count < PageSize) return new(plans, false);
        }
        return new(plans, true);
    }

    public async Task<PagedResult<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await CustomerByReference(CustomerReference(user), ct);
        if (customer?.Id is not int customerId) return new(Array.Empty<SubscriptionDto>(), false);
        var subscriptions = new List<SubscriptionDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await Call(t => _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            { CustomerId = customerId, Page = page, PerPage = PageSize }, cancellationToken: t), ct);
            subscriptions.AddRange(items.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)));
            if (items.Count < PageSize) return new(subscriptions, false);
        }
        return new(subscriptions, true);
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await Plans(ct);
        if (!plans.Items.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
        {
            if (plans.Truncated) throw new IncompleteCatalogException();
            throw new InvalidPlanException();
        }
        var customer = await EnsureCustomer(user, ct);
        if (customer.Id is not int customerId) throw new BillingPendingException();
        var key = "subscription:" + user.Id + ":" + handle;
        var reference = "eshop-subscription:" + user.Id + ":" + handle;
        var claimed = await Claim(key, ct);
        Subscription? existing;
        try { existing = await SubscriptionByReference(reference, ct); }
        catch { if (claimed) await Release(key, CancellationToken.None); throw; }
        if (existing != null)
        {
            if (existing.Id is not int existingId) throw new BillingPendingException();
            await Complete(key, existingId, ct);
            return ToDto(existing);
        }
        if (!claimed) throw new BillingPendingException();
        try
        {
            var created = await Call(t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription
                { ProductHandle = handle, CustomerId = customerId, Reference = reference, PaymentCollectionMethod = CollectionMethod.Remittance } }
            }, WriteOnce, t), ct);
            if (created.Subscription?.Id is not int createdId) throw new BillingPendingException();
            await Complete(key, createdId, ct);
            return ToDto(created.Subscription);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await Release(key, ct);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            var reconciled = await SubscriptionByReference(reference, CancellationToken.None);
            if (reconciled?.Id is int reconciledId)
            {
                await Complete(key, reconciledId, CancellationToken.None);
                return ToDto(reconciled);
            }
            throw new BillingPendingException();
        }
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidBillingAccountException();
        var key = "customer:" + user.Id;
        var reference = CustomerReference(user);
        var claimed = await Claim(key, ct);
        Customer? existing;
        try { existing = await CustomerByReference(reference, ct); }
        catch { if (claimed) await Release(key, CancellationToken.None); throw; }
        if (existing != null)
        {
            if (existing.Id is not int existingId) throw new BillingPendingException();
            await Complete(key, existingId, ct);
            return existing;
        }
        if (!claimed) throw new BillingPendingException();
        try
        {
            var email = user.Email;
            var response = await Call(t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer
                { FirstName = email.Split('@')[0], LastName = "Customer", Email = email, Reference = reference } }
            }, WriteOnce, t), ct);
            if (response.Customer.Id is not int createdId) throw new BillingPendingException();
            await Complete(key, createdId, ct);
            return response.Customer;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await Release(key, ct);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            var reconciled = await CustomerByReference(reference, CancellationToken.None);
            if (reconciled?.Id is int reconciledId)
            {
                await Complete(key, reconciledId, CancellationToken.None);
                return reconciled;
            }
            throw new BillingPendingException();
        }
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-customer:" + user.Id;

    private async Task<Customer?> CustomerByReference(string reference, CancellationToken ct)
    {
        try { return (await Call(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct)).Customer; }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> SubscriptionByReference(string reference, CancellationToken ct)
    {
        try { return (await Call(t => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t), ct)).Subscription; }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<bool> Claim(string key, CancellationToken ct)
    {
        var claim = new BillingClaim { Key = key };
        _db.BillingClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); return true; }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(x => x.Key == key, ct)) return false;
            throw;
        }
    }

    private async Task Release(string key, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.FindAsync(new object[] { key }, ct);
        if (claim != null) { _db.BillingClaims.Remove(claim); await _db.SaveChangesAsync(ct); }
    }

    private async Task Complete(string key, int providerId, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.FindAsync(new object[] { key }, ct);
        if (claim == null) throw new BillingPendingException();
        claim.ProviderId = providerId;
        await _db.SaveChangesAsync(ct);
    }

    private static SubscriptionDto ToDto(Subscription x) => new(x.Id, x.Product?.Handle, x.Product?.Name,
        x.ProductPriceInCents, x.Currency, x.State?.Value, x.CurrentPeriodEndsAt);
}
