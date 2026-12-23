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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public sealed class BillingConflictException : Exception { }
public sealed class InvalidPlanException : Exception { }
public sealed class CatalogLimitException : Exception { }

public sealed class SubscriptionService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext db) => (_client, _settings, _db) = (client, settings, db);

    private static string Reference(string category, string value) => "eshop-" + category + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private string CustomerReference(ApplicationUser user) => Reference("customer", _settings.Subdomain + "\n" + user.Id);
    private string SubscriptionReference(ApplicationUser user, string handle) => Reference("subscription", CustomerReference(user) + "\n" + handle);

    public async Task<IReadOnlyList<PlanDto>> Plans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= 100; page++)
        {
            var response = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            { ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = 200 }, cancellationToken: ct);
            plans.AddRange(response.Select(r => r.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new PlanDto(p.Handle!, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value)));
            if (response.Count < 200) return plans;
        }
        throw new CatalogLimitException();
    }

    // Returns false for an already claimed key. The PK is the atomic cross-process gate.
    private async Task<bool> Claim(string reference, CancellationToken ct)
    {
        var claim = new BillingClaim { Key = reference, Reference = reference };
        _db.BillingClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); return true; }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(x => x.Key == reference, ct)) return false;
            throw;
        }
    }

    private async Task ReleaseClaim(string reference)
    {
        var claim = await _db.BillingClaims.FindAsync(reference);
        if (claim != null) { _db.BillingClaims.Remove(claim); await _db.SaveChangesAsync(); }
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

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var ownsClaim = await Claim(reference, ct);
        Customer? existing;
        try { existing = await FindCustomer(reference, ct); }
        catch { if (ownsClaim) await ReleaseClaim(reference); throw; }
        if (existing != null) return existing;
        if (!ownsClaim) throw new BillingConflictException();
        try
        {
            return (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = user.UserName ?? "Shopper", LastName = "Customer", Email = user.Email!, Reference = reference } }
            }, cancellationToken: ct)).Customer;
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            // A lost response may hide a committed write. Never issue another create for this claim.
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var recovered = await FindCustomer(reference, recovery.Token);
            if (recovered != null) return recovered;
            throw;
        }
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || !(await Plans(ct)).Any(p => p.Handle == handle)) throw new InvalidPlanException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("The account must have an email address.");
        var customer = await EnsureCustomer(user, ct);
        if (customer.Id == null) throw new InvalidOperationException("Billing customer is missing its ID.");
        var reference = SubscriptionReference(user, handle);
        var ownsClaim = await Claim(reference, ct);
        Subscription? existing;
        try { existing = await FindSubscription(reference, ct); }
        catch { if (ownsClaim) await ReleaseClaim(reference); throw; }
        if (existing != null) return ToDto(existing);
        if (!ownsClaim) throw new BillingConflictException();
        try
        {
            var result = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            { Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customer.Id, Reference = reference, PaymentCollectionMethod = CollectionMethod.Remittance } } }, cancellationToken: ct);
            return ToDto(result.Subscription ?? throw new InvalidOperationException("Billing response was incomplete."));
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var recovered = await FindSubscription(reference, recovery.Token);
            if (recovered != null) return ToDto(recovered);
            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(user), ct);
        if (customer == null) return Array.Empty<SubscriptionDto>();
        if (customer.Id == null) throw new InvalidOperationException("Billing customer is missing its ID.");
        var results = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: ct);
        return results.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)).ToArray();
    }

    private static SubscriptionDto ToDto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents,
        s.Currency, s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);
}
