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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string? Handle, string? Name, long? PriceInCents, string? Currency, int? Interval, string? IntervalUnit, string CollectionMethod);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, string? CollectionMethod);
public class BillingPendingException : Exception { }
public class BillingUnavailableException : Exception { }
public class BillingRejectedException : Exception
{
    public BillingRejectedException(string message = "Billing details were rejected.") : base(message) { }
}
public class InvalidPlanException : Exception { }

public sealed class SubscriptionService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;
    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext db)
        => (_client, _settings, _db) = (client, settings, db);

    public async Task<PlanListDto> Plans(CancellationToken ct)
    {
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var collection = site.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance.Value,
            false => CollectionMethod.Invoice.Value,
            null => throw new BillingUnavailableException()
        };
        var products = new List<PlanDto>();
        for (var page = 1; page <= 100; page++)
        {
            var result = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = 200, IncludeArchived = false }, cancellationToken: ct);
            products.AddRange(result.Select(x => x.Product).Where(x => x.ArchivedAt == null && !string.IsNullOrWhiteSpace(x.Handle))
                .Select(x => new PlanDto(x.Handle, x.Name, x.PriceInCents, site.Currency, x.Interval, x.IntervalUnit?.Value, collection)));
            if (result.Count < 200) return new PlanListDto(products, false);
        }
        return new PlanListDto(products, true);
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 128) throw new InvalidPlanException();
        var plans = await Plans(ct);
        if (plans.Truncated) throw new BillingUnavailableException();
        var plan = plans.Plans.FirstOrDefault(x => string.Equals(x.Handle, handle, StringComparison.Ordinal));
        if (plan == null) throw new InvalidPlanException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new BillingRejectedException();
        var customer = await EnsureCustomer(user, ct);
        var key = ClaimKey("subscription", user.Id, handle);
        var (claim, ownsClaim) = await Claim(key, ct);
        if (!ownsClaim)
        {
            var existing = await FindSubscription(claim.Reference, ct);
            if (existing == null) throw new BillingPendingException();
            await Record(claim, existing.Id, ct);
            return Map(existing);
        }
        try
        {
            var result = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription
                {
                    ProductHandle = handle, CustomerId = customer, Reference = claim.Reference,
                    PaymentCollectionMethod = plan.CollectionMethod == CollectionMethod.Remittance.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice
                } }
            }, cancellationToken: ct);
            var subscription = result.Subscription ?? throw new BillingPendingException();
            await Record(claim, subscription.Id, ct);
            return Map(subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A rejected signup can still have produced a provider record.
            using var reconcile = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Subscription? existing;
            try { existing = await FindSubscription(claim.Reference, reconcile.Token); }
            catch (Exception lookup) when (lookup is SdkException || lookup is OperationCanceledException) { throw new BillingPendingException(); }
            if (existing != null)
            {
                await Record(claim, existing.Id, reconcile.Token);
                return Map(existing);
            }
            await Release(claim, reconcile.Token);
            var payment = ex.Error.TryGetErrorListResponseModel(out var error) &&
                error.Errors.Any(x => x.Contains("payment", StringComparison.OrdinalIgnoreCase) || x.Contains("card", StringComparison.OrdinalIgnoreCase));
            throw new BillingRejectedException(payment ? "The billing provider requires valid payment details for this plan." : "The billing provider rejected the subscription.");
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException || ex is BillingPendingException)
        {
            // A fresh independent deadline lets reconciliation run even after the client disconnects.
            using var reconcile = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var existing = await FindSubscription(claim.Reference, reconcile.Token);
                if (existing != null)
                {
                    await Record(claim, existing.Id, reconcile.Token);
                    return Map(existing);
                }
            }
            catch (Exception lookup) when (lookup is SdkException || lookup is OperationCanceledException) { }
            throw new BillingPendingException();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> MySubscriptions(ApplicationUser user, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.FindAsync(new object[] { CustomerKey(user) }, ct);
        if (claim == null) return Array.Empty<SubscriptionDto>();
        var customer = await FindCustomer(claim.Reference, ct);
        if (customer?.Id == null) throw new BillingPendingException();
        var result = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: ct);
        return result.Where(x => x.Subscription != null).Select(x => Map(x.Subscription!)).ToArray();
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var (claim, ownsClaim) = await Claim(CustomerKey(user), ct);
        if (!ownsClaim)
        {
            var existing = await FindCustomer(claim.Reference, ct);
            if (existing?.Id == null) throw new BillingPendingException();
            await Record(claim, existing.Id, ct);
            return existing.Id.Value;
        }
        try
        {
            var result = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer
                {
                    FirstName = user.UserName ?? user.Email!, LastName = "Shopper", Email = user.Email!, Reference = claim.Reference
                } }
            }, cancellationToken: ct);
            var id = result.Customer.Id ?? throw new BillingPendingException();
            await Record(claim, id, ct);
            return id;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            using var reconcile = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Customer? existing;
            try { existing = await FindCustomer(claim.Reference, reconcile.Token); }
            catch (Exception lookup) when (lookup is SdkException || lookup is OperationCanceledException) { throw new BillingPendingException(); }
            if (existing != null)
            {
                await Record(claim, existing.Id, reconcile.Token);
                return existing.Id!.Value;
            }
            await Release(claim, reconcile.Token);
            throw new BillingRejectedException("The billing provider rejected the customer details.");
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException || ex is BillingPendingException)
        {
            using var reconcile = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var existing = await FindCustomer(claim.Reference, reconcile.Token);
                if (existing?.Id != null)
                {
                    await Record(claim, existing.Id, reconcile.Token);
                    return existing.Id.Value;
                }
            }
            catch (Exception lookup) when (lookup is SdkException || lookup is OperationCanceledException) { }
            throw new BillingPendingException();
        }
    }

    private string CustomerKey(ApplicationUser user) => ClaimKey("customer", user.Id, "");
    private string ClaimKey(string kind, string userId, string handle)
    {
        var site = string.IsNullOrWhiteSpace(_settings.BaseUrl) ? _settings.Subdomain : _settings.BaseUrl;
        return kind + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(site.Length + ":" + site + userId.Length + ":" + userId + handle)));
    }
    private async Task<(BillingClaim claim, bool ownsClaim)> Claim(string key, CancellationToken ct)
    {
        // This avoids a routine duplicate-key error on retries. The primary key below
        // still arbitrates concurrent first requests that both observe no claim.
        var prior = await _db.BillingClaims.FindAsync(new object[] { key }, ct);
        if (prior != null) return (prior, false);
        var claim = new BillingClaim { Id = key, Reference = "eshop-" + Guid.NewGuid().ToString("N") };
        _db.BillingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (claim, true);
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.BillingClaims.FindAsync(new object[] { key }, ct);
            if (existing == null) throw;
            return (existing, false);
        }
    }

    private async Task Record(BillingClaim claim, int? id, CancellationToken ct)
    {
        if (id == null) throw new BillingPendingException();
        claim.RemoteId = id;
        await _db.SaveChangesAsync(ct);
    }

    private async Task Release(BillingClaim claim, CancellationToken ct)
    {
        _db.BillingClaims.Remove(claim);
        await _db.SaveChangesAsync(ct);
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
    private static SubscriptionDto Map(Subscription x) => new(x.Id, x.Product?.Handle, x.Product?.Name, x.ProductPriceInCents, x.Currency, x.State?.Value, x.CurrentPeriodEndsAt, x.PaymentCollectionMethod?.Value);
}
