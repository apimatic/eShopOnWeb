using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record PlanDto(string Handle, string? Name, long? PriceInCents, string? Currency, int? Interval, string? IntervalUnit);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public record PageResult<T>(IReadOnlyList<T> Items, bool Truncated);
public sealed class BillingPendingException : Exception { }
public sealed class PlanUnavailableException : Exception { }

public sealed class SubscriptionService
{
    private const int PageSize = 200, PageLimit = 20;
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext db)
        => (_client, _settings, _db) = (client, settings, db);

    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        return await action(budget.Token);
    }

    public async Task<PageResult<PlanDto>> Plans(CancellationToken token)
    {
        var site = await Site(token);
        var items = new List<PlanDto>();
        for (var page = 1; page <= PageLimit; page++)
        {
            var result = await Bounded(ct => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = PageSize }, cancellationToken: ct), token);
            items.AddRange(result.Select(x => x.Product).Where(x => x.ArchivedAt == null && x.RequireCreditCard != true && !string.IsNullOrWhiteSpace(x.Handle))
                .Select(x => new PlanDto(x.Handle!, x.Name, x.PriceInCents, site.Currency, x.Interval, x.IntervalUnit?.Value)));
            if (result.Count < PageSize) return new(items, false);
        }
        return new(items, true);
    }

    private async Task<Site> Site(CancellationToken token) => (await Bounded(ct => _client.Sites.ReadSite(cancellationToken: ct), token)).Site;

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;
    private static SubscriptionDto ToDto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents, s.Currency, s.State?.Value, s.CurrentPeriodEndsAt);

    private async Task<Customer?> FindCustomer(string reference, CancellationToken token)
    {
        try { return (await Bounded(ct => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), token)).Customer; }
        catch (ApiException e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken token)
    {
        try { return (await Bounded(ct => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct), token)).Subscription; }
        catch (ApiException e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    // A successful insert is the sole authorization to issue a provider write.
    private async Task<bool> TryClaim(BillingClaim claim, CancellationToken token)
    {
        _db.BillingClaims.Add(claim);
        try { await _db.SaveChangesAsync(token); return true; }
        catch (Exception e) when (e is DbUpdateException || e is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(x => x.Key == claim.Key, token)) return false;
            throw;
        }
    }

    private async Task Release(BillingClaim claim)
    {
        _db.BillingClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task Complete(BillingClaim claim)
    {
        claim.Resolved = true;
        await _db.SaveChangesAsync(CancellationToken.None);
        _db.Entry(claim).State = EntityState.Detached;
    }

    public async Task ReconcilePending(CancellationToken token)
    {
        string? after = null;
        while (true)
        {
            var claims = await _db.BillingClaims.Where(x => !x.Resolved && (after == null || string.Compare(x.Key, after) > 0))
                .OrderBy(x => x.Key).Take(100).ToListAsync(token);
            if (claims.Count == 0) return;
            foreach (var claim in claims)
            {
                try
                {
                    var found = claim.Key.StartsWith("customer:", StringComparison.Ordinal)
                        ? (object?)await FindCustomer(claim.Reference, token)
                        : await FindSubscription(claim.Reference, token);
                    if (found != null) await Complete(claim);
                }
                catch (SdkException) { /* Retry on the next scan. */ }
            }
            after = claims[^1].Key;
        }
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken token)
    {
        var reference = CustomerReference(user);
        var existing = await FindCustomer(reference, token);
        if (existing != null) return existing;
        var claim = new BillingClaim { Key = "customer:" + user.Id, Reference = reference };
        if (!await TryClaim(claim, token))
            return await FindCustomer(reference, token) ?? throw new BillingPendingException();
        try
        {
            var name = user.UserName ?? user.Email ?? "Shopper";
            var customer = (await Bounded(ct => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = name, LastName = name, Email = user.Email!, Reference = reference } }
            }, cancellationToken: ct), token)).Customer;
            await Complete(claim);
            return customer;
        }
        catch (Exception e) when (e is SdkException || e is OperationCanceledException)
        {
            // Do not use the disconnected request token for reconciliation.
            var checkedProvider = false;
            try { var found = await FindCustomer(reference, CancellationToken.None); checkedProvider = true; if (found != null) { await Complete(claim); return found; } }
            catch (Exception lookup) when (lookup is SdkException || lookup is OperationCanceledException) { }
            if (checkedProvider && e is ApiException<CreateCustomerError> api && api.StatusCode == HttpStatusCode.UnprocessableEntity)
            { await Release(claim); throw; }
            throw new BillingPendingException();
        }
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken token)
    {
        var plans = await Plans(token);
        if (plans.Truncated || !plans.Items.Any(x => x.Handle == handle)) throw new PlanUnavailableException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new PlanUnavailableException();
        var site = await Site(token);
        if (!site.RelationshipInvoicingEnabled.HasValue) throw new BillingPendingException();
        var collection = site.RelationshipInvoicingEnabled.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var customer = await EnsureCustomer(user, token);
        if (!customer.Id.HasValue) throw new BillingPendingException();
        var key = "subscription:" + user.Id + ":" + handle;
        var claim = new BillingClaim { Key = key, Reference = "eshop-sub-" + Guid.NewGuid().ToString("N") };
        if (!await TryClaim(claim, token))
        {
            var prior = await _db.BillingClaims.AsNoTracking().SingleAsync(x => x.Key == key, token);
            return ToDto(await FindSubscription(prior.Reference, token) ?? throw new BillingPendingException());
        }
        try
        {
            var response = await Bounded(ct => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customer.Id, Reference = claim.Reference, PaymentCollectionMethod = collection, ReceivesInvoiceEmails = "false" } }
            }, cancellationToken: ct), token);
            var subscription = response.Subscription ?? throw new BillingPendingException();
            await Complete(claim);
            return ToDto(subscription);
        }
        catch (Exception e) when (e is SdkException || e is OperationCanceledException)
        {
            var checkedProvider = false;
            try { var found = await FindSubscription(claim.Reference, CancellationToken.None); checkedProvider = true; if (found != null) { await Complete(claim); return ToDto(found); } }
            catch (Exception lookup) when (lookup is SdkException || lookup is OperationCanceledException) { }
            if (checkedProvider && e is ApiException<CreateSubscriptionError> api && api.StatusCode == HttpStatusCode.UnprocessableEntity)
            { await Release(claim); throw; }
            throw new BillingPendingException();
        }
    }

    public async Task<PageResult<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken token)
    {
        var customer = await FindCustomer(CustomerReference(user), token);
        if (customer?.Id is not int id) return new(Array.Empty<SubscriptionDto>(), false);
        var items = new List<SubscriptionDto>();
        for (var page = 1; page <= PageLimit; page++)
        {
            var result = await Bounded(ct => _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest { CustomerId = id, Page = page, PerPage = PageSize }, cancellationToken: ct), token);
            items.AddRange(result.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)));
            if (result.Count < PageSize) return new(items, false);
        }
        return new(items, true);
    }
}
