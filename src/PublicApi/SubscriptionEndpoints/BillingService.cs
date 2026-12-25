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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public record PageResult<T>(IReadOnlyList<T> Items, bool Truncated);
public sealed class BillingPendingException : Exception { }
public sealed class BillingRejectedException : Exception { }

public sealed class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext db, ILogger<BillingService> logger)
        => (_client, _settings, _db, _logger) = (client, settings, db, logger);

    private static string Key(string kind, string input) =>
        kind + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    public async Task<PageResult<PlanDto>> Plans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(new()
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = PageSize
            }, cancellationToken: ct);
            plans.AddRange(items.Select(x => x.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new PlanDto(p.Handle!, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value)));
            if (items.Count < PageSize) return new(plans, false);
        }
        return new(plans, true);
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await Plans(ct);
        if (plans.Truncated) throw new InvalidOperationException("The plan catalog is incomplete.");
        if (!plans.Items.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
            throw new ArgumentException("Plan is not available.");

        var customer = await EnsureCustomer(user, ct);
        var id = Key("subscription:", user.Id + "\0" + handle);
        var (claim, owned) = await Claim(id, user.Id, "subscription", handle, ct);
        if (!owned)
        {
            var existing = await FindSubscription(claim.Reference, ct);
            if (existing != null)
            {
                await Complete(claim, existing.Id, ct);
                return ToDto(existing);
            }
            throw new BillingPendingException();
        }

        try
        {
            var result = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customer, Reference = claim.Reference, PaymentCollectionMethod = CollectionMethod.Remittance }
                }
            }, cancellationToken: ct);
            var subscription = result.Subscription;
            if (subscription?.Id == null) throw new BillingPendingException();
            await Complete(claim, subscription.Id, CancellationToken.None);
            return ToDto(subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var found = await FindSubscription(claim.Reference, timeout.Token);
                if (found?.Id != null)
                {
                    await Complete(claim, found.Id, timeout.Token);
                    return ToDto(found);
                }
            }
            catch (Exception lookupError) when (lookupError is SdkException or OperationCanceledException or DbUpdateException)
            {
                throw new BillingPendingException();
            }
            await Release(claim);
            throw new BillingRejectedException();
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingPendingException or DbUpdateException)
        {
            _logger.LogWarning("Subscription creation needs reconciliation ({ErrorType}).", ex.GetType().Name);
            var found = await ReconcileSubscription(claim);
            if (found != null) return ToDto(found);
            throw new BillingPendingException();
        }
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email)) throw new ArgumentException("The account must have an email address.");
        var id = Key("customer:", user.Id);
        var (claim, owned) = await Claim(id, user.Id, "customer", null, ct);
        if (claim.Complete && claim.ProviderId.HasValue) return claim.ProviderId.Value;

        Customer? existing;
        try { existing = await FindCustomer(claim.Reference, ct); }
        catch
        {
            // This claim has not reached a provider write yet.
            if (owned) await Release(claim);
            throw;
        }
        if (existing?.Id != null)
        {
            await Complete(claim, existing.Id, ct);
            return existing.Id.Value;
        }
        if (!owned) throw new BillingPendingException();

        try
        {
            var result = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = "eShop", LastName = "Customer", Email = user.Email, Reference = claim.Reference }
                }
            }, cancellationToken: ct);
            if (result.Customer.Id == null) throw new BillingPendingException();
            await Complete(claim, result.Customer.Id, CancellationToken.None);
            return result.Customer.Id.Value;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var found = await FindCustomer(claim.Reference, timeout.Token);
                if (found?.Id != null)
                {
                    await Complete(claim, found.Id, timeout.Token);
                    return found.Id.Value;
                }
            }
            catch (Exception lookupError) when (lookupError is SdkException or OperationCanceledException or DbUpdateException)
            {
                throw new BillingPendingException();
            }
            await Release(claim);
            throw new BillingRejectedException();
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingPendingException or DbUpdateException)
        {
            _logger.LogWarning("Customer creation needs reconciliation ({ErrorType}).", ex.GetType().Name);
            var found = await ReconcileCustomer(claim);
            if (found?.Id != null) return found.Id.Value;
            throw new BillingPendingException();
        }
    }

    private async Task<(BillingClaim Claim, bool Owned)> Claim(string id, string userId, string kind, string? handle, CancellationToken ct)
    {
        var tracked = _db.BillingClaims.Local.FirstOrDefault(x => x.Id == id);
        if (tracked != null) return (tracked, false);
        var claim = new BillingClaim { Id = id, UserId = userId, Kind = kind, ProductHandle = handle, Reference = "eshop-" + Guid.NewGuid().ToString("N") };
        try
        {
            _db.BillingClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            return (claim, true);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (existing == null) throw;
            return (existing, false);
        }
    }

    private async Task Complete(BillingClaim claim, int? providerId, CancellationToken ct)
    {
        if (!providerId.HasValue) return;
        claim = _db.BillingClaims.Local.FirstOrDefault(x => x.Id == claim.Id) ?? claim;
        if (_db.Entry(claim).State == EntityState.Detached) _db.BillingClaims.Attach(claim);
        claim.ProviderId = providerId;
        claim.Complete = true;
        await _db.SaveChangesAsync(ct);
        _db.Entry(claim).State = EntityState.Detached;
    }

    private async Task Release(BillingClaim claim)
    {
        claim = _db.BillingClaims.Local.FirstOrDefault(x => x.Id == claim.Id) ?? claim;
        if (_db.Entry(claim).State == EntityState.Detached) _db.BillingClaims.Attach(claim);
        _db.BillingClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try { return (await _client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct)).Customer; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try { return (await _client.Subscriptions.FindSubscription(new() { Reference = reference }, cancellationToken: ct)).Subscription; }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Customer?> ReconcileCustomer(BillingClaim claim)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var customer = await FindCustomer(claim.Reference, timeout.Token);
            if (customer?.Id != null) await Complete(claim, customer.Id, timeout.Token);
            return customer;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or DbUpdateException)
        {
            _logger.LogWarning("Customer reconciliation deferred ({ErrorType}).", ex.GetType().Name);
            return null;
        }
    }

    private async Task<Subscription?> ReconcileSubscription(BillingClaim claim)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var subscription = await FindSubscription(claim.Reference, timeout.Token);
            if (subscription?.Id != null) await Complete(claim, subscription.Id, timeout.Token);
            return subscription;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or DbUpdateException)
        {
            _logger.LogWarning("Subscription reconciliation deferred ({ErrorType}).", ex.GetType().Name);
            return null;
        }
    }

    public async Task Recover(CancellationToken ct)
    {
        string? after = null;
        while (!ct.IsCancellationRequested)
        {
            var claims = await _db.BillingClaims.AsNoTracking()
                .Where(x => !x.Complete && (after == null || string.Compare(x.Id, after) > 0))
                .OrderBy(x => x.Id).Take(100).ToListAsync(ct);
            if (claims.Count == 0) break;
            foreach (var claim in claims)
            {
                if (claim.Kind == "customer") await ReconcileCustomer(claim);
                else if (claim.Kind == "subscription") await ReconcileSubscription(claim);
            }
            after = claims[^1].Id;
        }
    }

    public async Task<PageResult<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(x => x.Id == Key("customer:", user.Id), ct);
        if (claim == null) return new(Array.Empty<SubscriptionDto>(), false);
        var customer = await FindCustomer(claim.Reference, ct);
        if (customer?.Id == null) throw new BillingPendingException();
        var subscriptions = new List<SubscriptionDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.Subscriptions.ListSubscriptions(new()
            {
                CustomerId = customer.Id, Page = page, PerPage = PageSize
            }, cancellationToken: ct);
            subscriptions.AddRange(items.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)));
            if (items.Count < PageSize) return new(subscriptions, false);
        }
        return new(subscriptions, true);
    }

    private static SubscriptionDto ToDto(Subscription subscription) => new(
        subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
        subscription.ProductPriceInCents, subscription.Currency, subscription.State?.Value,
        subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
}
