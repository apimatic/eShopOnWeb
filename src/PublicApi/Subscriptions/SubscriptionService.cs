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
public record PlansDto(IReadOnlyList<PlanDto> Plans, bool Incomplete);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public sealed class BillingPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }
public sealed class BillingRejectedException : Exception { }

public sealed class SubscriptionService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;
    private readonly ILogger<SubscriptionService> _log;
    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext db, ILogger<SubscriptionService> log)
        => (_client, _settings, _db, _log) = (client, settings, db, log);

    public async Task<PlansDto> Plans(CancellationToken ct)
    {
        const int size = 200, cap = 100;
        var plans = new List<PlanDto>();
        for (var page = 1; page <= cap; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = size, IncludeArchived = false
            }, cancellationToken: ct);
            plans.AddRange(products.Select(x => x.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new PlanDto(p.Handle, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value)));
            if (products.Count < size) return new PlansDto(plans, false);
        }
        return new PlansDto(plans, true);
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await Plans(ct);
        if (plans.Incomplete) throw new BillingPendingException();
        if (!plans.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) throw new InvalidPlanException();
        var customerId = await EnsureCustomer(user, ct);
        var key = Key("subscription", user.Id, _settings.ProductFamilyHandle, handle);
        var reference = "eshop-s-" + key;
        var (claim, isNew) = await Claim(key, reference, ct);
        if (!isNew)
        {
            var found = await FindSubscription(reference, ct);
            if (found != null) return Map(found);
            throw new BillingPendingException();
        }
        // A previous local store may have been restored; check the stable provider reference first.
        Subscription? existing;
        try { existing = await FindSubscription(reference, ct); }
        catch { await Release(claim); throw; }
        if (existing != null)
        {
            await Record(claim, existing.Id, ct);
            return Map(existing);
        }
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { CustomerId = customerId, ProductHandle = handle, Reference = reference, PaymentCollectionMethod = CollectionMethod.Remittance } }
            }, cancellationToken: ct);
            var subscription = response.Subscription ?? throw new BillingPendingException();
            await Record(claim, subscription.Id, ct);
            return Map(subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity &&
            ex.Error.TryGetErrorListResponseModel(out var error) && !error.AdditionalProperties.ContainsKey("action_link"))
        {
            Subscription? found;
            try { found = await FindSubscription(reference, CancellationToken.None); }
            catch (SdkException) { throw new BillingPendingException(); }
            if (found != null) { await Record(claim, found.Id, CancellationToken.None); return Map(found); }
            await Release(claim);
            throw new BillingRejectedException();
        }
        catch (SdkException ex)
        {
            _log.LogWarning("Subscription write returned {ErrorType}; reconciling reference", ex.GetType().Name);
            var found = await ReconcileSubscription(reference);
            if (found != null) { await Record(claim, found.Id, CancellationToken.None); return Map(found); }
            throw new BillingPendingException();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var reference = "eshop-c-" + Key("customer", user.Id);
        var customer = await FindCustomer(reference, ct);
        if (customer?.Id is not int id) return Array.Empty<SubscriptionDto>();
        var subscriptions = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = id }, cancellationToken: ct);
        return subscriptions.Where(x => x.Subscription != null).Select(x => Map(x.Subscription!)).ToArray();
    }

    public async Task ReconcilePending(CancellationToken ct)
    {
        var claims = await _db.BillingClaims.Where(x => x.ProviderId == null)
            .OrderBy(x => x.LastReconciledAt).Take(100).ToListAsync(ct);
        foreach (var claim in claims)
        {
            try
            {
                int? id = claim.Reference.StartsWith("eshop-c-", StringComparison.Ordinal)
                    ? (await FindCustomer(claim.Reference, ct))?.Id
                    : claim.Reference.StartsWith("eshop-s-", StringComparison.Ordinal)
                        ? (await FindSubscription(claim.Reference, ct))?.Id : null;
                claim.LastReconciledAt = DateTimeOffset.UtcNow;
                if (id != null) claim.ProviderId = id;
                await _db.SaveChangesAsync(ct);
            }
            catch (SdkException ex)
            {
                _log.LogWarning("Billing reconciliation deferred: {ErrorType}", ex.GetType().Name);
                claim.LastReconciledAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(claim).State = EntityState.Detached;
            }
        }
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("The account needs an email address for billing.");
        var key = Key("customer", user.Id);
        var reference = "eshop-c-" + key;
        var (claim, isNew) = await Claim(key, reference, ct);
        if (claim.ProviderId is int known) return known;
        Customer? customer;
        try { customer = await FindCustomer(reference, ct); }
        catch { if (isNew) await Release(claim); throw; }
        if (customer?.Id is int existing) { await Record(claim, existing, ct); return existing; }
        if (!isNew) throw new BillingPendingException();
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = user.UserName ?? user.Email, LastName = "Customer", Email = user.Email, Reference = reference } }
            }, cancellationToken: ct);
            var id = created.Customer.Id ?? throw new BillingPendingException();
            await Record(claim, id, ct);
            return id;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity &&
            ex.Error.TryGetCustomerErrorResponseModel(out _))
        {
            Customer? found;
            try { found = await FindCustomer(reference, CancellationToken.None); }
            catch (SdkException) { throw new BillingPendingException(); }
            if (found?.Id is int id) { await Record(claim, id, CancellationToken.None); return id; }
            await Release(claim);
            throw new BillingRejectedException();
        }
        catch (SdkException ex)
        {
            _log.LogWarning("Customer write returned {ErrorType}; reconciling reference", ex.GetType().Name);
            var found = await ReconcileCustomer(reference);
            if (found?.Id is int id) { await Record(claim, id, CancellationToken.None); return id; }
            throw new BillingPendingException();
        }
    }

    private async Task<(BillingClaim Claim, bool IsNew)> Claim(string id, string reference, CancellationToken ct)
    {
        var claim = new BillingClaim { Id = id, Reference = reference };
        _db.BillingClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); return (claim, true); }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (existing == null) throw;
            return (existing, false);
        }
    }

    private async Task Record(BillingClaim claim, int? id, CancellationToken ct)
    {
        if (id == null) throw new BillingPendingException();
        if (_db.Entry(claim).State == EntityState.Detached) _db.BillingClaims.Attach(claim);
        claim.ProviderId = id;
        await _db.SaveChangesAsync(ct);
    }

    private async Task Release(BillingClaim claim)
    {
        if (_db.Entry(claim).State == EntityState.Detached) _db.BillingClaims.Attach(claim);
        _db.BillingClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        var result = await _client.Customers.ReadCustomerByReferenceAsResult(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
        if (result.StatusCode == HttpStatusCode.NotFound) return null;
        return result.GetResponseOrThrow().Customer;
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        var result = await _client.Subscriptions.FindSubscriptionAsResult(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
        if (result.StatusCode == HttpStatusCode.NotFound) return null;
        return result.GetResponseOrThrow().Subscription;
    }
    private async Task<Customer?> ReconcileCustomer(string reference)
    {
        try { return await FindCustomer(reference, CancellationToken.None); }
        catch (SdkException) { return null; }
    }
    private async Task<Subscription?> ReconcileSubscription(string reference)
    {
        try { return await FindSubscription(reference, CancellationToken.None); }
        catch (SdkException) { return null; }
    }
    private static string Key(params string[] values) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", values)))).ToLowerInvariant();
    private static SubscriptionDto Map(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents ?? s.CurrentBillingAmountInCents, s.Currency, s.State?.Value, s.CurrentPeriodEndsAt ?? s.NextAssessmentAt);
}
