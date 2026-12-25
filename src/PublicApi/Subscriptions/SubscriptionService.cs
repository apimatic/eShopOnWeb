using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record PlansResult(IReadOnlyList<PlanDto> Plans, bool Truncated, string? Currency, string CollectionMethod);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public record EnrollmentResult(string Status, SubscriptionDto? Subscription);

public sealed class SubscriptionService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;
    private readonly ILogger<SubscriptionService> _log;
    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext db, ILogger<SubscriptionService> log)
        => (_client, _settings, _db, _log) = (client, settings, db, log);

    public async Task<PlansResult> Plans(CancellationToken ct)
    {
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        if (_settings.RequireTestSite && site.Test != true)
            throw new InvalidOperationException("Development billing requires a Maxio test site.");
        var collectionMethod = site.RelationshipInvoicingEnabled switch
        {
            true => "remittance",
            false => "invoice",
            _ => throw new InvalidOperationException("The billing site's invoicing mode is unavailable.")
        };
        var plans = new List<PlanDto>();
        for (var page = 1; page <= 100; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = 200
            }, cancellationToken: ct);
            plans.AddRange(products.Select(x => x.Product).Where(x => x.ArchivedAt == null && !string.IsNullOrWhiteSpace(x.Handle))
                .Select(x => new PlanDto(x.Handle, x.Name, x.PriceInCents, x.Interval, x.IntervalUnit?.Value)));
            if (products.Count < 200) return new(plans, false, site.Currency, collectionMethod);
        }
        return new(plans, true, site.Currency, collectionMethod);
    }

    public async Task<EnrollmentResult> Subscribe(ApplicationUser user, string handle)
    {
        var plans = await Plans(CancellationToken.None);
        if (plans.Truncated) throw new InvalidOperationException("The plan catalog is incomplete.");
        if (!plans.Plans.Any(x => x.Handle == handle)) throw new ArgumentException("The selected plan is not available.");
        var collectionMethod = plans.CollectionMethod == "remittance" ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var claim = new SubscriptionClaim
        {
            UserId = user.Id, PlanHandle = handle,
            CustomerReference = "eshop-customer-" + user.Id,
            SubscriptionReference = "eshop-subscription-" + user.Id
        };
        _db.SubscriptionClaims.Add(claim);
        try { await _db.SaveChangesAsync(); }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.SubscriptionClaims.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user.Id);
            if (existing == null) throw;
            if (existing.PlanHandle != handle) return new("different_plan", null);
            return await GetClaim(existing);
        }

        Customer? customer;
        try
        {
            customer = await FindCustomer(claim.CustomerReference);
            if (customer == null)
            {
                try
                {
                    customer = (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest { Customer = new CreateCustomer
                        {
                            FirstName = "eShop", LastName = "Customer", Email = user.Email!, Reference = claim.CustomerReference
                        }}
                    })).Customer;
                }
                catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
                {
                    _log.LogWarning("Customer creation outcome requires reconciliation: {ErrorType}", ex.GetType().Name);
                    customer = await FindCustomer(claim.CustomerReference);
                    if (customer == null) return await Unknown(claim, "customer_unknown");
                }
            }
            if (customer.Id == null) return await Unknown(claim, "customer_unknown");
            if (!await ClaimSubscriptionWrite(claim)) return new("pending", null);
            return await CreateSubscription(claim, customer.Id.Value, collectionMethod);
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            _log.LogWarning("Billing outcome remains unresolved: {ErrorType}", ex.GetType().Name);
            return await Unknown(claim, claim.Status == "subscription_pending" ? "subscription_unknown" : "customer_unknown");
        }
    }

    private async Task<bool> ClaimSubscriptionWrite(SubscriptionClaim claim)
    {
        claim.Status = "subscription_pending";
        claim.UpdatedAtUtc = DateTime.UtcNow;
        try { await _db.SaveChangesAsync(); return true; }
        catch (DbUpdateConcurrencyException) { _db.Entry(claim).State = EntityState.Detached; return false; }
    }

    private async Task<EnrollmentResult> CreateSubscription(SubscriptionClaim claim, int customerId, CollectionMethod collectionMethod)
    {
        Subscription? subscription;
        try
        {
            subscription = (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription
                {
                    CustomerId = customerId, ProductHandle = claim.PlanHandle, Reference = claim.SubscriptionReference,
                    PaymentCollectionMethod = collectionMethod
                }}
            })).Subscription;
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            _log.LogWarning("Subscription creation outcome requires reconciliation: {ErrorType}", ex.GetType().Name);
            subscription = await FindSubscription(claim.SubscriptionReference);
            if (subscription == null) return await Unknown(claim, "subscription_unknown");
        }
        if (subscription == null) return await Unknown(claim, "subscription_unknown");
        claim.Status = "complete";
        claim.UpdatedAtUtc = DateTime.UtcNow;
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { _db.Entry(claim).State = EntityState.Detached; }
        return new("complete", Map(subscription));
    }

    // A stale claim is never resent. First establish whether the provider created the object.
    public async Task ReconcilePending()
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-1);
        var claims = await _db.SubscriptionClaims.Where(x => x.Status != "complete" && x.UpdatedAtUtc < cutoff)
            .OrderBy(x => x.UpdatedAtUtc).Take(100).ToListAsync();
        foreach (var claim in claims)
        {
            try
            {
                var resolved = false;
                if (claim.Status.StartsWith("subscription_", StringComparison.Ordinal))
                {
                    if (await FindSubscription(claim.SubscriptionReference) != null)
                    {
                        claim.Status = "complete";
                        claim.UpdatedAtUtc = DateTime.UtcNow;
                        await _db.SaveChangesAsync();
                        resolved = true;
                    }
                }
                else
                {
                    var customer = await FindCustomer(claim.CustomerReference);
                    if (customer?.Id != null)
                    {
                        var site = (await _client.Sites.ReadSite()).Site;
                        if (_settings.RequireTestSite && site.Test != true)
                            throw new InvalidOperationException("Development billing requires a Maxio test site.");
                        if (site.RelationshipInvoicingEnabled != null)
                        {
                            var method = site.RelationshipInvoicingEnabled.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice;
                            if (await ClaimSubscriptionWrite(claim)) await CreateSubscription(claim, customer.Id.Value, method);
                            resolved = true;
                        }
                    }
                }
                if (!resolved)
                {
                    claim.UpdatedAtUtc = DateTime.UtcNow;
                    await _db.SaveChangesAsync();
                }
            }
            catch (DbUpdateConcurrencyException) { _db.Entry(claim).State = EntityState.Detached; }
            catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
            {
                _log.LogWarning("Billing reconciliation failed: {ErrorType}", ex.GetType().Name);
                if (_db.Entry(claim).State != EntityState.Detached)
                {
                    claim.UpdatedAtUtc = DateTime.UtcNow;
                    try { await _db.SaveChangesAsync(); }
                    catch (DbUpdateConcurrencyException) { _db.Entry(claim).State = EntityState.Detached; }
                }
            }
        }
    }

    public async Task<EnrollmentResult> Mine(string userId)
    {
        var claim = await _db.SubscriptionClaims.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == userId);
        return claim == null ? new("none", null) : await GetClaim(claim);
    }

    private async Task<EnrollmentResult> GetClaim(SubscriptionClaim claim)
    {
        var subscription = await FindSubscription(claim.SubscriptionReference);
        return subscription == null ? new("pending", null) : new("complete", Map(subscription));
    }

    private async Task<Customer?> FindCustomer(string reference)
    {
        try { return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference })).Customer; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference)
    {
        try { return (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference })).Subscription; }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<EnrollmentResult> Unknown(SubscriptionClaim claim, string status)
    {
        claim.Status = status;
        claim.UpdatedAtUtc = DateTime.UtcNow;
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { _db.Entry(claim).State = EntityState.Detached; }
        return new("pending", null);
    }

    private static SubscriptionDto Map(Subscription x) => new(x.Id, x.Product?.Handle, x.Product?.Name,
        x.ProductPriceInCents, x.Currency, x.State?.Value, x.NextAssessmentAt ?? x.CurrentPeriodEndsAt);
}
