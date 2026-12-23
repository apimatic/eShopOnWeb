using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record PlanList(IReadOnlyList<PlanDto> Plans, string? Currency, string? PaymentCollectionMethod, bool HasMore);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod, long? BalanceInCents);

public sealed class SubscriptionService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext db, ILogger<SubscriptionService> logger)
        => (_client, _settings, _db, _logger) = (client, settings, db, logger);

    private string Reference(string kind, string userId, string? plan = null)
    {
        var site = string.IsNullOrWhiteSpace(_settings.Subdomain) ? _settings.BaseUrl : _settings.Subdomain.Trim().ToLowerInvariant();
        var input = $"{site}\n{kind}\n{userId}\n{plan}";
        return "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    public async Task<PlanList> ListPlans(CancellationToken ct) => (await GetOffers(ct)).Plans;

    private async Task<(PlanList Plans, bool? RelationshipInvoicing)> GetOffers(CancellationToken ct)
    {
        const int pageSize = 200, maxPages = 20;
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var paymentMethod = site.RelationshipInvoicingEnabled switch { true => "remittance", false => "invoice", null => null };
        var products = new List<PlanDto>();
        for (var page = 1; page <= maxPages; page++)
        {
            var response = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct);
            products.AddRange(response.Select(x => x.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new PlanDto(p.Handle!, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value)));
            if (response.Count < pageSize) return (new PlanList(products, site.Currency, paymentMethod, false), site.RelationshipInvoicingEnabled);
        }
        return (new PlanList(products, site.Currency, paymentMethod, true), site.RelationshipInvoicingEnabled);
    }

    private async Task<bool> Claim(BillingClaim claim, CancellationToken ct)
    {
        _db.BillingClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); return true; }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException || ex is InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(c => c.Key == claim.Key, ct)) return false;
            throw;
        }
    }

    private async Task Release(BillingClaim claim)
    {
        _db.BillingClaims.Remove(claim);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException) { await _db.Entry(claim).ReloadAsync(CancellationToken.None); }
    }

    private async Task Record(BillingClaim claim, int id, CancellationToken ct)
    {
        claim.ProviderId = id;
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(claim).ReloadAsync(ct);
            if (claim.ProviderId != id) throw;
        }
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try { return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer; }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try { return (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription; }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<int?> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = Reference("customer", user.Id);
        var claim = new BillingClaim { Key = reference, Reference = reference, Kind = "customer", UserId = user.Id };
        var owner = await Claim(claim, ct);
        if (!owner) claim = (await _db.BillingClaims.SingleAsync(c => c.Key == reference, ct));
        if (claim.ProviderId is int id) return id;
        Customer? customer;
        try { customer = await FindCustomer(reference, ct); }
        catch { if (owner) await Release(claim); throw; }
        if (customer?.Id is int found)
        {
            await Record(claim, found, ct);
            return found;
        }
        if (!owner) return null;
        try
        {
            customer = (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = "Shopper", LastName = "Account", Email = user.Email!, Reference = reference } }
            }, cancellationToken: ct)).Customer;
            if (customer.Id is not int created) return null;
            await Record(claim, created, CancellationToken.None);
            return created;
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            _logger.LogWarning("Customer creation uncertain: {ErrorType} status {Status}", ex.GetType().Name, (ex as ApiException)?.StatusCode);
            // The claim remains pending even if the immediate re-read cannot settle the write.
            try
            {
                var resolved = await ReconcileCustomer(claim, CancellationToken.None);
                if (resolved != null) return resolved;
                if (ex is ApiException<CreateCustomerError> rejected && rejected.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    await Release(claim);
                    throw;
                }
                return null;
            }
            catch (ApiException<CreateCustomerError>) { throw; }
            catch (SdkException) { return null; }
        }
    }

    private async Task<int?> ReconcileCustomer(BillingClaim claim, CancellationToken ct)
    {
        var customer = await FindCustomer(claim.Reference, ct);
        if (customer?.Id is not int id) return null;
        await Record(claim, id, ct);
        return id;
    }

    public async Task<(SubscriptionDto? Subscription, bool InvalidPlan)> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var (plans, relationshipInvoicing) = await GetOffers(ct);
        if (plans.HasMore) throw new InvalidOperationException("Plan catalog exceeds the supported limit.");
        if (!plans.Plans.Any(p => p.Handle == handle)) return (null, true);
        if (relationshipInvoicing == null) throw new InvalidOperationException("Billing site did not report its invoicing mode.");
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("The account needs an email address.");
        var customerId = await EnsureCustomer(user, ct);
        if (customerId == null) return (null, false);

        var reference = Reference("subscription", user.Id, handle);
        var claim = new BillingClaim { Key = reference, Reference = reference, Kind = "subscription", UserId = user.Id, PlanHandle = handle };
        var owner = await Claim(claim, ct);
        if (!owner) claim = await _db.BillingClaims.SingleAsync(c => c.Key == reference, ct);
        Subscription? subscription;
        try { subscription = await FindSubscription(reference, ct); }
        catch { if (owner) await Release(claim); throw; }
        if (subscription?.Id is int existing)
        {
            await Record(claim, existing, ct);
            return (ToDto(subscription), false);
        }
        if (!owner) return (null, false);
        try
        {
            subscription = (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { CustomerId = customerId, ProductHandle = handle, Reference = reference, PaymentCollectionMethod = relationshipInvoicing.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice } }
            }, cancellationToken: ct)).Subscription;
            if (subscription?.Id is int created)
            {
                await Record(claim, created, CancellationToken.None);
                return (ToDto(subscription), false);
            }
            return (null, false);
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            _logger.LogWarning("Subscription creation uncertain: {ErrorType} status {Status}", ex.GetType().Name, (ex as ApiException)?.StatusCode);
            try
            {
                subscription = await FindSubscription(reference, CancellationToken.None);
                if (subscription?.Id is int found) { await Record(claim, found, CancellationToken.None); return (ToDto(subscription), false); }
            }
            catch (SdkException) { }
            return (null, false);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var reference = Reference("customer", user.Id);
        var claim = await _db.BillingClaims.SingleOrDefaultAsync(c => c.Key == reference, ct);
        if (claim == null) return Array.Empty<SubscriptionDto>();
        var id = claim.ProviderId ?? await ReconcileCustomer(claim, ct);
        if (id == null) return Array.Empty<SubscriptionDto>();
        var items = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = id.Value }, cancellationToken: ct);
        return items.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)).ToArray();
    }

    public async Task ReconcilePending(CancellationToken ct)
    {
        string cursor = "";
        while (true)
        {
            var claims = await _db.BillingClaims.Where(c => c.ProviderId == null && string.Compare(c.Key, cursor) > 0)
                .OrderBy(c => c.Key).Take(100).ToListAsync(ct);
            if (claims.Count == 0) return;
            foreach (var claim in claims)
            {
                cursor = claim.Key;
                try
                {
                    if (claim.Kind == "customer") await ReconcileCustomer(claim, ct);
                    else if (claim.Kind == "subscription")
                    {
                        var subscription = await FindSubscription(claim.Reference, ct);
                        if (subscription?.Id is int id) await Record(claim, id, ct);
                    }
                }
                catch (SdkException) { /* retry on the next sweep */ }
                if (claim.ProviderId == null && claim.CreatedAt < DateTimeOffset.UtcNow.AddMinutes(-5))
                    _logger.LogWarning("Billing claim {ClaimKey} ({Kind}) remains unresolved since {CreatedAt}", claim.Key, claim.Kind, claim.CreatedAt);
            }
        }
    }

    private static SubscriptionDto ToDto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt, s.PaymentCollectionMethod?.Value, s.BalanceInCents);
}
