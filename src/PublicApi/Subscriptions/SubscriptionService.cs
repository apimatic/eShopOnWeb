using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record PlanList(IReadOnlyList<PlanDto> Plans, string? Currency, bool Truncated);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);
public record SubscriptionList(IReadOnlyList<SubscriptionDto> Subscriptions, IReadOnlyList<string> PendingPlans);
public sealed class BillingPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }

public sealed class SubscriptionService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingSettings _settings;
    private readonly CatalogContext _db;
    private readonly IHostEnvironment _environment;
    public SubscriptionService(MaxioAdvancedBillingClient client, BillingSettings settings, CatalogContext db, IHostEnvironment environment)
        => (_client, _settings, _db, _environment) = (client, settings, db, environment);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string UserKey(ApplicationUser user) => Hash(user.Id);
    private string SiteKey() => Hash(_settings.BaseUrl ?? _settings.Subdomain);
    private string CustomerKey(ApplicationUser user) => "c:" + SiteKey() + ":" + UserKey(user);
    private string SubscriptionPrefix(ApplicationUser user) => "s:" + SiteKey() + ":" + UserKey(user) + ":";
    private string SubscriptionKey(ApplicationUser user, string handle) => SubscriptionPrefix(user) + Hash(handle);

    public async Task<PlanList> Plans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var currency = (await _client.Sites.ReadSite(cancellationToken: ct)).Site.Currency;
        const int pageSize = 200;
        for (var page = 1; page <= 100; page++)
        {
            var result = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = pageSize
            }, cancellationToken: ct);
            plans.AddRange(result.Select(x => x.Product).Where(x => x.ArchivedAt == null && !string.IsNullOrWhiteSpace(x.Handle))
                .Select(x => new PlanDto(x.Handle!, x.Name, x.PriceInCents, x.Interval, x.IntervalUnit?.Value)));
            if (result.Count < pageSize) return new PlanList(plans, currency, false);
        }
        return new PlanList(plans, currency, true);
    }

    // The primary key is the concurrency boundary, including when using EF's in-memory store.
    private async Task<(BillingClaim Claim, bool Acquired)> Claim(string key, string? plan, CancellationToken ct)
    {
        var prior = await _db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(x => x.Key == key, ct);
        if (prior != null) return (prior, false);
        var claim = new BillingClaim { Key = key, Reference = "eshop-" + Guid.NewGuid().ToString("N"), PlanHandle = plan };
        _db.BillingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            _db.Entry(claim).State = EntityState.Detached;
            return (claim, true);
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(x => x.Key == key, ct);
            if (existing == null) throw;
            return (existing, false);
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

    private async Task SaveId(BillingClaim claim, int id, CancellationToken ct)
    {
        var stored = await _db.BillingClaims.FindAsync(new object[] { claim.Key }, ct);
        if (stored != null) { stored.ProviderId = id; await _db.SaveChangesAsync(ct); _db.Entry(stored).State = EntityState.Detached; }
    }

    private async Task Release(BillingClaim claim, CancellationToken ct)
    {
        var stored = await _db.BillingClaims.FindAsync(new object[] { claim.Key }, ct);
        if (stored != null) { _db.BillingClaims.Remove(stored); await _db.SaveChangesAsync(ct); }
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var (claim, acquired) = await Claim(CustomerKey(user), null, ct);
        if (claim.ProviderId is int id) return id;
        var found = acquired ? null : await FindCustomer(claim.Reference, ct);
        if (found?.Id is int existing) { await SaveId(claim, existing, ct); return existing; }
        if (!acquired) throw new BillingPendingException();
        try
        {
            var email = user.Email ?? throw new InvalidOperationException("The authenticated user has no email address.");
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer
                {
                    FirstName = user.UserName ?? email, LastName = "Customer", Email = email, Reference = claim.Reference
                } }
            }, cancellationToken: ct);
            if (created.Customer.Id is not int createdId) throw new BillingPendingException();
            await SaveId(claim, createdId, ct);
            return createdId;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var customer = await FindCustomer(claim.Reference, CancellationToken.None);
            if (customer?.Id is int reconciled) { await SaveId(claim, reconciled, CancellationToken.None); return reconciled; }
            await Release(claim, CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            var customer = await FindCustomer(claim.Reference, CancellationToken.None);
            if (customer?.Id is int reconciled) { await SaveId(claim, reconciled, CancellationToken.None); return reconciled; }
            throw new BillingPendingException();
        }
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 200) throw new InvalidPlanException();
        var offered = await Plans(ct);
        if (offered.Truncated || !offered.Plans.Any(x => string.Equals(x.Handle, handle, StringComparison.Ordinal))) throw new InvalidPlanException();
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        if (_environment.IsDevelopment() && site.Test != true) throw new InvalidOperationException("Development billing requires a Maxio test site.");
        if (site.RelationshipInvoicingEnabled == null) throw new InvalidOperationException("Maxio site invoicing architecture is unavailable.");
        var collectionMethod = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var customerId = await EnsureCustomer(user, ct);
        var (claim, acquired) = await Claim(SubscriptionKey(user, handle), handle, ct);
        if (!acquired)
        {
            var existing = await FindSubscription(claim.Reference, ct);
            if (existing == null) throw new BillingPendingException();
            return ToDto(existing);
        }
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription
                { ProductHandle = handle, CustomerId = customerId, Reference = claim.Reference, PaymentCollectionMethod = collectionMethod } }
            }, cancellationToken: ct);
            var created = response.Subscription;
            if (created?.Id is not int id) throw new BillingPendingException();
            await SaveId(claim, id, ct);
            return ToDto(created);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var found = await FindSubscription(claim.Reference, CancellationToken.None);
            if (found?.Id is int id) { await SaveId(claim, id, CancellationToken.None); return ToDto(found); }
            await Release(claim, CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            var found = await FindSubscription(claim.Reference, CancellationToken.None);
            if (found?.Id is int id) { await SaveId(claim, id, CancellationToken.None); return ToDto(found); }
            throw new BillingPendingException();
        }
    }

    public async Task<SubscriptionList> Mine(ApplicationUser user, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(x => x.Key == CustomerKey(user), ct);
        if (claim == null) return new SubscriptionList(Array.Empty<SubscriptionDto>(), Array.Empty<string>());
        var customerId = claim.ProviderId ?? (await FindCustomer(claim.Reference, ct))?.Id;
        if (customerId == null) throw new BillingPendingException();
        if (claim.ProviderId == null) await SaveId(claim, customerId.Value, ct);
        var subscriptions = (await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: ct))
            .Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)).ToList();
        var claims = await _db.BillingClaims.AsNoTracking().Where(x => x.Key.StartsWith(SubscriptionPrefix(user)) && x.ProviderId == null).ToListAsync(ct);
        var pending = new List<string>();
        foreach (var pendingClaim in claims)
        {
            var found = await FindSubscription(pendingClaim.Reference, ct);
            if (found?.Id is int id)
            {
                await SaveId(pendingClaim, id, ct);
                if (!subscriptions.Any(x => x.Id == id)) subscriptions.Add(ToDto(found));
            }
            else if (pendingClaim.PlanHandle != null) pending.Add(pendingClaim.PlanHandle);
        }
        return new SubscriptionList(subscriptions, pending);
    }

    private static SubscriptionDto ToDto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents, s.Currency, s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt, s.PaymentCollectionMethod?.Value);
}
