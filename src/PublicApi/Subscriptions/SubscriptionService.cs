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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

public record PlanDto(string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record PlansDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public record SubscribeRequest(string? PlanHandle);
public sealed class BillingConflictException : Exception { public BillingConflictException(string message) : base(message) { } }
public sealed class InvalidPlanException : Exception { }

public sealed class SubscriptionService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext db) => (_client, _settings, _db) = (client, settings, db);

    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        return await call(timeout.Token);
    }

    public async Task<PlansDto> Plans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= 10; page++)
        {
            var items = await Bounded(t => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            { ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = 200 }, cancellationToken: t), ct);
            plans.AddRange(items.Select(x => x.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new PlanDto(p.Handle, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value)));
            if (items.Count < 200) return new PlansDto(plans, false);
        }
        return new PlansDto(plans, true);
    }

    // Claims must not collide when this database is used with another billing site.
    private string ClaimKey(string reference)
    {
        var site = string.IsNullOrWhiteSpace(_settings.BaseUrl) ? _settings.Subdomain : _settings.BaseUrl;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(site))) + ":" + reference;
    }
    private static string CustomerReference(ApplicationUser u) => "eshop-customer-" + u.Id;
    private static string SubscriptionReference(ApplicationUser u, string plan) => "eshop-subscription-" + u.Id + "-" + plan;
    private static SubscriptionDto OwnedDto(Subscription s, int customerId)
    {
        if (s.Customer?.Id != customerId)
            throw new BillingConflictException("Subscription ownership could not be confirmed.");
        return Dto(s);
    }
    private static SubscriptionDto Dto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State?.Value, s.NextAssessmentAt);

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try { return (await Bounded(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct)).Customer; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }
    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try { return (await Bounded(t => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t), ct)).Subscription; }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<bool> Claim(string key, CancellationToken ct)
    {
        var claim = new BillingWriteClaim { Key = key };
        _db.BillingWriteClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); _db.Entry(claim).State = EntityState.Detached; return true; }
        catch (DbUpdateException) { _db.Entry(claim).State = EntityState.Detached; if (await _db.BillingWriteClaims.AsNoTracking().AnyAsync(x => x.Key == key, ct)) return false; throw; }
        catch (ArgumentException) { _db.Entry(claim).State = EntityState.Detached; if (await _db.BillingWriteClaims.AsNoTracking().AnyAsync(x => x.Key == key, ct)) return false; throw; }
    }
    private async Task Release(string key)
    {
        var claim = await _db.BillingWriteClaims.FindAsync(key);
        if (claim != null) { _db.BillingWriteClaims.Remove(claim); await _db.SaveChangesAsync(); }
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var existing = await FindCustomer(reference, ct);
        if (existing != null) return existing;
        if (!await Claim(ClaimKey(reference), ct))
            return await FindCustomer(reference, ct) ?? throw new BillingConflictException("Customer creation is pending reconciliation. Try again later.");
        try
        {
            var customer = new CreateCustomer { FirstName = user.UserName ?? "Customer", LastName = "Customer", Email = user.Email!, Reference = reference };
            return (await Bounded(t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest { Body = new CreateCustomerRequest { Customer = customer } }, NoRetry, t), ct)).Customer;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity) { await Release(ClaimKey(reference)); throw; }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            // The claim remains if the write might have reached Maxio, including caller cancellation.
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await FindCustomer(reference, recovery.Token) ?? throw new BillingConflictException("Customer creation is pending reconciliation. Try again later.");
        }
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 160 || user.Id.Length > 120 || string.IsNullOrWhiteSpace(user.Email)) throw new InvalidPlanException();
        var catalog = await Plans(ct);
        if (catalog.Truncated) throw new BillingConflictException("Plan catalog is incomplete; subscription is unavailable.");
        var plan = catalog.Plans.SingleOrDefault(x => string.Equals(x.Handle, handle, StringComparison.Ordinal));
        if (plan == null) throw new InvalidPlanException();
        var customer = await EnsureCustomer(user, ct);
        if (!customer.Id.HasValue) throw new BillingConflictException("Billing customer has no ID.");
        var reference = SubscriptionReference(user, handle);
        var existing = await FindSubscription(reference, ct);
        if (existing != null) return OwnedDto(existing, customer.Id.Value);
        if (!await Claim(ClaimKey(reference), ct))
            return OwnedDto(await FindSubscription(reference, ct) ?? throw new BillingConflictException("Subscription creation is pending reconciliation. Try again later."), customer.Id.Value);
        try
        {
            var body = new CreateSubscription { CustomerId = customer.Id, ProductHandle = handle, Reference = reference, PaymentCollectionMethod = CollectionMethod.Remittance };
            var response = await Bounded(t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = body } }, NoRetry, t), ct);
            return OwnedDto(response.Subscription ?? throw new BillingConflictException("Subscription creation is pending reconciliation. Try again later."), customer.Id.Value);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity) { await Release(ClaimKey(reference)); throw; }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return OwnedDto(await FindSubscription(reference, recovery.Token) ?? throw new BillingConflictException("Subscription creation is pending reconciliation. Try again later."), customer.Id.Value);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(user), ct);
        if (customer == null)
        {
            var claimKey = ClaimKey(CustomerReference(user));
            if (await _db.BillingWriteClaims.AsNoTracking().AnyAsync(x => x.Key == claimKey, ct))
                throw new BillingConflictException("Customer creation is pending reconciliation. Try again later.");
            return Array.Empty<SubscriptionDto>();
        }
        if (!customer.Id.HasValue) throw new BillingConflictException("Billing customer has no ID.");
        var result = await Bounded(t => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: t), ct);
        return result.Where(x => x.Subscription != null).Select(x => Dto(x.Subscription!)).ToList();
    }
}



