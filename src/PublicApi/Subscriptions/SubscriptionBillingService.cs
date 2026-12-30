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
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record PlansResult(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, string? PaymentCollectionMethod, DateTimeOffset? NextBillingDate);
public sealed class BillingPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }

public sealed class SubscriptionBillingService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;
    private readonly ILogger<SubscriptionBillingService> _logger;
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };
    private const int PageSize = 200;
    private const int MaxPages = 20;

    public SubscriptionBillingService(MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext db, ILogger<SubscriptionBillingService> logger)
    {
        _client = client; _settings = settings; _db = db; _logger = logger;
    }

    private static string CustomerReference(string userId) => "eshop-c-" + userId;
    private static string SubscriptionReference(string userId, string handle) => "eshop-s-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId + "\n" + handle))).ToLowerInvariant();
    private static string ClaimId(string reference) => reference;

    public async Task<PlansResult> ListPlans(CancellationToken cancellationToken)
    {
        var plans = new List<PlanDto>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = PageSize, IncludeArchived = false
            }, cancellationToken: budget.Token);
            plans.AddRange(products.Select(x => x.Product).Where(x => x.ArchivedAt == null && x.RequireCreditCard != true && !string.IsNullOrWhiteSpace(x.Handle))
                .Select(x => new PlanDto(x.Handle!, x.Name, x.PriceInCents, x.Interval, x.IntervalUnit?.Value)));
            if (products.Count < PageSize) return new PlansResult(plans, false);
        }
        return new PlansResult(plans, true);
    }

    // The database primary key is the synchronization point across API instances.
    private async Task<bool> Claim(string id, CancellationToken ct)
    {
        var claim = new BillingWriteClaim { Id = ClaimId(id) };
        _db.BillingWriteClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); _db.Entry(claim).State = EntityState.Detached; return true; }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingWriteClaims.AsNoTracking().AnyAsync(x => x.Id == id, ct)) return false;
            throw;
        }
    }

    private async Task Release(string id)
    {
        var claim = await _db.BillingWriteClaims.FindAsync(id);
        if (claim != null) { _db.BillingWriteClaims.Remove(claim); await _db.SaveChangesAsync(); }
    }

    private async Task MarkResolved(string id, int providerId)
    {
        var claim = await _db.BillingWriteClaims.FindAsync(id);
        if (claim == null) throw new InvalidOperationException("Billing claim disappeared during reconciliation.");
        claim.Status = "resolved";
        claim.ProviderId = providerId;
        await _db.SaveChangesAsync();
        _db.Entry(claim).State = EntityState.Detached;
    }

    private static bool DefinitiveRejection(ApiException e) => (int)e.StatusCode >= 400 && (int)e.StatusCode < 500 && e.StatusCode != HttpStatusCode.RequestTimeout && (int)e.StatusCode != 422 && (int)e.StatusCode != 425 && (int)e.StatusCode != 429;

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct); budget.CancelAfter(TimeSpan.FromSeconds(15));
        try { return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: budget.Token)).Customer; }
        catch (ApiException e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct); budget.CancelAfter(TimeSpan.FromSeconds(15));
        try { return (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: budget.Token)).Subscription; }
        catch (ApiException e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        var claimed = await Claim(reference, ct);
        Customer? existing;
        try { existing = await FindCustomer(reference, ct); }
        catch { if (claimed) await Release(reference); throw; }
        if (existing?.Id != null) { await MarkResolved(reference, existing.Id.Value); return existing; }
        if (existing != null) throw new BillingPendingException();
        if (!claimed) throw new BillingPendingException();
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = user.UserName ?? "Customer", LastName = "Customer", Email = user.Email!, Reference = reference } }
            }, WriteOnce, budget.Token);
            if (response.Customer.Id == null) throw new BillingPendingException();
            await MarkResolved(reference, response.Customer.Id.Value);
            return response.Customer;
        }
        catch (ApiException e) when (DefinitiveRejection(e)) { await Release(reference); throw; }
        catch (Exception e) when (e is SdkException || e is OperationCanceledException || e is BillingPendingException)
        {
            _logger.LogWarning("Customer creation outcome uncertain; reconciling by reference.");
            try { var found = await FindCustomer(reference, CancellationToken.None); if (found?.Id != null) { await MarkResolved(reference, found.Id.Value); return found; } }
            catch (Exception lookup) when (lookup is SdkException || lookup is OperationCanceledException) { _logger.LogWarning("Customer reconciliation unavailable."); }
            throw new BillingPendingException();
        }
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email) || string.IsNullOrWhiteSpace(handle)) throw new InvalidPlanException();
        var offered = await ListPlans(ct);
        if (offered.Truncated || !offered.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) throw new InvalidPlanException();
        var customer = await EnsureCustomer(user, ct);
        var reference = SubscriptionReference(user.Id, handle);
        var claimed = await Claim(reference, ct);
        Subscription? existing;
        try { existing = await FindSubscription(reference, ct); }
        catch { if (claimed) await Release(reference); throw; }
        if (existing?.Id != null) { await MarkResolved(reference, existing.Id.Value); return Map(existing); }
        if (existing != null) throw new BillingPendingException();
        if (!claimed) throw new BillingPendingException();
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { CustomerId = customer.Id, ProductHandle = handle, Reference = reference, PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance } }
            }, WriteOnce, budget.Token);
            if (response.Subscription?.Id == null) throw new BillingPendingException();
            await MarkResolved(reference, response.Subscription.Id.Value);
            return Map(response.Subscription);
        }
        catch (ApiException e) when (DefinitiveRejection(e)) { await Release(reference); throw; }
        catch (Exception e) when (e is SdkException || e is OperationCanceledException || e is BillingPendingException)
        {
            _logger.LogWarning("Subscription creation outcome uncertain; reconciling by reference.");
            try { var found = await FindSubscription(reference, CancellationToken.None); if (found?.Id != null) { await MarkResolved(reference, found.Id.Value); return Map(found); } }
            catch (Exception lookup) when (lookup is SdkException || lookup is OperationCanceledException) { _logger.LogWarning("Subscription reconciliation unavailable."); }
            throw new BillingPendingException();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(user.Id), ct);
        if (customer?.Id == null) return Array.Empty<SubscriptionDto>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct); budget.CancelAfter(TimeSpan.FromSeconds(15));
        var subscriptions = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: budget.Token);
        return subscriptions.Where(s => s.Subscription != null).Select(s => Map(s.Subscription!)).ToArray();
    }

    private static SubscriptionDto Map(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State?.Value, s.PaymentCollectionMethod?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);
}
