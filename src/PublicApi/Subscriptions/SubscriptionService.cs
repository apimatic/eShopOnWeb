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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);
public record PagedResult<T>(IReadOnlyList<T> Items, bool Truncated);

public sealed class BillingPendingException : Exception { }
public sealed class BillingDataException : Exception { }
public sealed class InvalidPlanException : Exception { }

public sealed class SubscriptionService
{
    private const int PageSize = 200;
    private const int PageLimit = 10;
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext db)
        => (_client, _settings, _db) = (client, settings, db);

    private static async Task<T> Call<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        return await action(timeout.Token);
    }

    public async Task<PagedResult<PlanDto>> Plans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= PageLimit; page++)
        {
            var items = await Call(token => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = PageSize
            }, cancellationToken: token), ct);
            plans.AddRange(items.Select(x => x.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new PlanDto(p.Handle!, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value)));
            if (items.Count < PageSize) return new(plans, false);
        }
        return new(plans, true);
    }

    public async Task<PagedResult<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(user.Id, ct);
        if (customer == null)
        {
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(c => c.Id == "customer:" + user.Id, ct))
                throw new BillingPendingException();
            return new(Array.Empty<SubscriptionDto>(), false);
        }
        var subscriptions = new List<SubscriptionDto>();
        for (var page = 1; page <= PageLimit; page++)
        {
            var items = await Call(token => _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customer.Value, Page = page, PerPage = PageSize
            }, cancellationToken: token), ct);
            if (items.Any(x => x.Subscription?.Customer?.Id != customer.Value)) throw new BillingDataException();
            subscriptions.AddRange(items.Select(x => Map(x.Subscription!)));
            if (items.Count < PageSize) return new(subscriptions, false);
        }
        return new(subscriptions, true);
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await Plans(ct);
        if (plans.Truncated) throw new BillingPendingException();
        if (!plans.Items.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) throw new InvalidPlanException();
        var customerId = await EnsureCustomer(user, ct);
        var claimId = "subscription:" + user.Id + ":" + handle;
        var reference = claimId;
        if (!await TryClaim(claimId, ct))
        {
            var existing = await FindOwnedSubscription(reference, customerId, handle, ct);
            return existing != null ? Map(existing) : throw new BillingPendingException();
        }
        Subscription? recovered;
        try { recovered = await FindOwnedSubscription(reference, customerId, handle, ct); }
        catch
        {
            // No provider write has happened yet, so this claim can safely be released.
            await ReleaseClaim(claimId, CancellationToken.None);
            throw;
        }
        if (recovered != null)
        {
            await CompleteClaim(claimId, recovered.Id, ct);
            return Map(recovered);
        }
        try
        {
            var response = await Call(token => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription
                {
                    CustomerId = customerId, ProductHandle = handle, Reference = reference, PaymentCollectionMethod = CollectionMethod.Remittance
                }}
            }, WriteOptions, token), ct);
            var subscription = response.Subscription ?? throw new BillingPendingException();
            if (!Matches(subscription, reference, customerId, handle)) throw new BillingPendingException();
            await CompleteClaim(claimId, subscription.Id, ct);
            return Map(subscription);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await ReleaseClaim(claimId, CancellationToken.None);
            throw;
        }
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var found = await FindCustomer(user.Id, ct);
        if (found.HasValue) return found.Value;
        var claimId = "customer:" + user.Id;
        if (!await TryClaim(claimId, ct))
            return await FindCustomer(user.Id, ct) ?? throw new BillingPendingException();
        try
        {
            var response = await Call(token => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer
                {
                    FirstName = "eShop", LastName = "Shopper", Email = user.Email ?? user.UserName!, Reference = CustomerReference(user.Id)
                }}
            }, WriteOptions, token), ct);
            if (response.Customer.Reference != CustomerReference(user.Id)) throw new BillingPendingException();
            var id = response.Customer.Id ?? throw new BillingPendingException();
            await CompleteClaim(claimId, id, ct);
            return id;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await ReleaseClaim(claimId, CancellationToken.None);
            throw;
        }
    }

    private static string CustomerReference(string userId) => "eshop-user:" + userId;

    private async Task<int?> FindCustomer(string userId, CancellationToken ct)
    {
        try
        {
            var response = await Call(token => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest
                { Reference = CustomerReference(userId) }, cancellationToken: token), ct);
            if (response.Customer.Reference != CustomerReference(userId)) throw new BillingPendingException();
            return response.Customer.Id ?? throw new BillingPendingException();
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindOwnedSubscription(string reference, int customerId, string handle, CancellationToken ct)
    {
        try
        {
            var result = (await Call(token => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest
                { Reference = reference }, cancellationToken: token), ct)).Subscription;
            if (result == null || !Matches(result, reference, customerId, handle))
                throw new BillingPendingException();
            return result;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<bool> TryClaim(string id, CancellationToken ct)
    {
        var claim = new BillingClaim { Id = id };
        _db.BillingClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); return true; }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(c => c.Id == id, ct)) return false;
            throw;
        }
    }

    private async Task CompleteClaim(string id, int? providerId, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.FindAsync(new object[] { id }, ct);
        if (claim != null) { claim.ProviderId = providerId; await _db.SaveChangesAsync(ct); }
    }

    private async Task ReleaseClaim(string id, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.FindAsync(new object[] { id }, ct);
        if (claim != null) { _db.BillingClaims.Remove(claim); await _db.SaveChangesAsync(ct); }
    }

    private static SubscriptionDto Map(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents, s.Currency, s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt, s.PaymentCollectionMethod?.Value);

    private static bool Matches(Subscription s, string reference, int customerId, string handle) =>
        s.Customer?.Id == customerId && s.Product?.Handle == handle && s.Reference == reference;
}
