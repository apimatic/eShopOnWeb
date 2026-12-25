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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public sealed class BillingPendingException : Exception { }
public sealed class PlanNotOfferedException : Exception { }

public sealed class SubscriptionBillingService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingSettings _settings;
    private readonly CatalogContext _db;
    private readonly ILogger<SubscriptionBillingService> _log;

    public SubscriptionBillingService(MaxioAdvancedBillingClient client, BillingSettings settings, CatalogContext db, ILogger<SubscriptionBillingService> log)
        => (_client, _settings, _db, _log) = (client, settings, db, log);

    public async Task<IReadOnlyList<PlanDto>> Plans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= 100; page++)
        {
            var results = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = 200
            }, cancellationToken: ct);
            plans.AddRange(results.Select(x => x.Product).Where(x => x.ArchivedAt == null && !string.IsNullOrWhiteSpace(x.Handle))
                .Select(x => new PlanDto(x.Handle!, x.Name, x.PriceInCents, x.Interval, x.IntervalUnit?.Value)));
            if (results.Count < 200) return plans;
        }
        throw new InvalidOperationException("The plan catalog is too large to retrieve completely.");
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await Plans(ct);
        if (!plans.Any(x => string.Equals(x.Handle, handle, StringComparison.Ordinal))) throw new PlanNotOfferedException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("The account needs an email address.");
        var customerId = await EnsureCustomer(user, ct);
        var reference = Reference("subscription", user.Id, handle);
        var (claim, acquired) = await Claim(reference, ct);
        Subscription? existing;
        try { existing = await FindSubscription(reference, ct); }
        catch { if (acquired) await Release(claim); throw; }
        if (existing != null) return await SaveSubscription(claim, existing);
        if (!acquired) throw new BillingPendingException();
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { CustomerId = customerId, ProductHandle = handle, Reference = reference, PaymentCollectionMethod = CollectionMethod.Remittance } }
            }, cancellationToken: ct);
            return await SaveSubscription(claim, response.Subscription ?? throw new BillingPendingException());
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await Release(claim);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingPendingException)
        {
            _log.LogWarning("Subscription creation outcome is uncertain; reconciling by reference.");
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { existing = await FindSubscription(reference, recovery.Token); }
            catch (Exception retryEx) when (retryEx is SdkException or OperationCanceledException) { }
            if (existing != null) return await SaveSubscription(claim, existing);
            throw new BillingPendingException();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(Reference("customer", user.Id), ct);
        if (customer?.Id == null) return Array.Empty<SubscriptionDto>();
        var subscriptions = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: ct);
        return subscriptions.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)).ToArray();
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = Reference("customer", user.Id);
        var (claim, acquired) = await Claim(reference, ct);
        Customer? customer;
        try { customer = await FindCustomer(reference, ct); }
        catch { if (acquired) await Release(claim); throw; }
        if (customer?.Id is int existingId) { await SaveId(claim, existingId); return existingId; }
        if (!acquired) throw new BillingPendingException();
        try
        {
            var result = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = "Shopper", LastName = "Account", Email = user.Email!, Reference = reference } }
            }, cancellationToken: ct);
            if (result.Customer.Id is not int id) throw new BillingPendingException();
            await SaveId(claim, id);
            return id;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await Release(claim);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingPendingException)
        {
            _log.LogWarning("Customer creation outcome is uncertain; reconciling by reference.");
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { customer = await FindCustomer(reference, recovery.Token); }
            catch (Exception retryEx) when (retryEx is SdkException or OperationCanceledException) { }
            if (customer?.Id is int id) { await SaveId(claim, id); return id; }
            throw new BillingPendingException();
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

    private async Task<(BillingClaim Claim, bool Acquired)> Claim(string reference, CancellationToken ct)
    {
        var prior = await _db.BillingClaims.FindAsync(new object[] { reference }, ct);
        if (prior != null) return (prior, false);
        var claim = new BillingClaim { Key = reference, Reference = reference };
        _db.BillingClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); return (claim, true); }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var previous = await _db.BillingClaims.FindAsync(new object[] { reference }, ct);
            if (previous == null) throw;
            return (previous, false);
        }
    }

    private async Task SaveId(BillingClaim claim, int id) { claim.ProviderId = id; await _db.SaveChangesAsync(CancellationToken.None); }
    private async Task Release(BillingClaim claim) { _db.BillingClaims.Remove(claim); await _db.SaveChangesAsync(CancellationToken.None); }
    private async Task<SubscriptionDto> SaveSubscription(BillingClaim claim, Subscription subscription)
    {
        if (subscription.Id is not int id) throw new BillingPendingException();
        await SaveId(claim, id);
        return ToDto(subscription);
    }
    private static SubscriptionDto ToDto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);
    private string Reference(params string[] values)
    {
        var site = string.IsNullOrWhiteSpace(_settings.BaseUrl) ? _settings.Subdomain : _settings.BaseUrl;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(site + "\n" + string.Join("\n", values)))).ToLowerInvariant();
    }
}
