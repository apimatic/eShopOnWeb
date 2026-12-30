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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record PlanDto(string Handle, string? Name, long? PriceInCents, string? Currency, int? Interval, string? IntervalUnit);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public record PageResult<T>(IReadOnlyList<T> Items, bool Truncated);
public sealed class BillingPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }

public sealed class SubscriptionBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 20;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingConfiguration _settings;
    private readonly CatalogContext _db;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(MaxioAdvancedBillingClient client, BillingConfiguration settings,
        CatalogContext db, ILogger<SubscriptionBillingService> logger)
        => (_client, _settings, _db, _logger) = (client, settings, db, logger);

    private static string Reference(string kind, string value) =>
        "eshop-" + kind + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private string SiteIdentity => _settings.BaseUrl ?? _settings.Subdomain;
    private string CustomerReference(ApplicationUser user) => Reference("customer", SiteIdentity + "\n" + user.Id);
    private string SubscriptionReference(ApplicationUser user, string handle) =>
        Reference("subscription", SiteIdentity + "\n" + user.Id + "\n" + _settings.ProductFamilyHandle + "\n" + handle);

    public async Task<PageResult<PlanDto>> Plans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var currency = (await _client.Sites.ReadSite(cancellationToken: ct)).Site.Currency;
        for (var page = 1; page <= MaxPages; page++)
        {
            var results = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = PageSize, IncludeArchived = false }, cancellationToken: ct);
            plans.AddRange(results.Select(x => x.Product).Where(x => x.ArchivedAt == null && !string.IsNullOrEmpty(x.Handle))
                .Select(x => new PlanDto(x.Handle!, x.Name, x.PriceInCents, currency, x.Interval, x.IntervalUnit?.ToString())));
            if (results.Count < PageSize) return new(plans, false);
        }
        return new(plans, true);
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

    private async Task<bool> Claim(string key, CancellationToken ct)
    {
        var claim = new BillingClaim { Key = key };
        try { _db.BillingClaims.Add(claim); await _db.SaveChangesAsync(ct); return true; }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException || ex is InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(x => x.Key == key, ct)) return false;
            throw;
        }
    }

    private async Task Complete(string key)
    {
        var claim = await _db.BillingClaims.FindAsync(key);
        if (claim != null) { claim.Complete = true; await _db.SaveChangesAsync(); }
    }

    private async Task Release(string key)
    {
        var claim = await _db.BillingClaims.FindAsync(key);
        if (claim != null) { _db.BillingClaims.Remove(claim); await _db.SaveChangesAsync(); }
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var existing = await FindCustomer(reference, ct);
        if (existing != null) return existing;
        if (!await Claim(reference, ct))
            return await FindCustomer(reference, ct) ?? throw new BillingPendingException();

        try
        {
            var name = (user.UserName ?? user.Email ?? "Shopper").Split('@')[0];
            var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer
                { FirstName = name, LastName = "Customer", Email = user.Email ?? throw new InvalidOperationException("Account email is required."), Reference = reference } }
            }, NoRetry, ct);
            await Complete(reference);
            return response.Customer;
        }
        catch (Exception ex)
        {
            // The provider may have committed even when the client did not receive a usable response.
            try
            {
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var found = await FindCustomer(reference, recovery.Token);
                if (found != null) { await Complete(reference); return found; }
                if (ex is ApiException<CreateCustomerError> api && api.StatusCode == HttpStatusCode.UnprocessableEntity)
                    await Release(reference);
            }
            catch (Exception recoveryError) { _logger.LogWarning("Customer reconciliation failed: {ErrorType}", recoveryError.GetType().Name); }
            throw;
        }
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await Plans(ct);
        if (!plans.Items.Any(x => string.Equals(x.Handle, handle, StringComparison.Ordinal)))
        {
            if (plans.Truncated) throw new BillingPendingException();
            throw new InvalidPlanException();
        }
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        if (site.RelationshipInvoicingEnabled == null) throw new InvalidOperationException("Billing architecture is unavailable.");
        var customer = await EnsureCustomer(user, ct);
        var customerId = customer.Id ?? throw new InvalidOperationException("Maxio customer has no ID.");
        var reference = SubscriptionReference(user, handle);
        var existing = await FindSubscription(reference, ct);
        if (existing != null) return Confirmed(existing, customerId, handle);
        if (!await Claim(reference, ct))
            return Confirmed(await FindSubscription(reference, ct) ?? throw new BillingPendingException(), customerId, handle);
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription
                { ProductHandle = handle, CustomerId = customerId, Reference = reference,
                  PaymentCollectionMethod = site.RelationshipInvoicingEnabled.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice } }
            }, NoRetry, ct);
            var subscription = response.Subscription ?? throw new InvalidOperationException("Maxio returned no subscription.");
            await Complete(reference);
            return Confirmed(subscription, customerId, handle);
        }
        catch (Exception ex)
        {
            try
            {
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var found = await FindSubscription(reference, recovery.Token);
                if (found != null && found.State?.ToString() != "pending" && found.State?.ToString() != "failed_to_create")
                { await Complete(reference); return Confirmed(found, customerId, handle); }
                if (ex is ApiException<CreateSubscriptionError> api && api.StatusCode == HttpStatusCode.UnprocessableEntity)
                    await Release(reference);
            }
            catch (Exception recoveryError) { _logger.LogWarning("Subscription reconciliation failed: {ErrorType}", recoveryError.GetType().Name); }
            throw;
        }
    }

    public async Task<PageResult<SubscriptionDto>> MySubscriptions(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(user), ct);
        if (customer == null) return new(Array.Empty<SubscriptionDto>(), false);
        var id = customer.Id ?? throw new InvalidOperationException("Maxio customer has no ID.");
        var list = new List<SubscriptionDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var results = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest { CustomerId = id, Page = page, PerPage = PageSize }, cancellationToken: ct);
            list.AddRange(results.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)));
            if (results.Count < PageSize) return new(list, false);
        }
        return new(list, true);
    }

    private static SubscriptionDto ToDto(Subscription s) =>
        new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State?.ToString(), s.CurrentPeriodEndsAt);

    private static SubscriptionDto Confirmed(Subscription s, int customerId, string handle)
    {
        if (s.Customer?.Id != customerId) throw new InvalidOperationException("Subscription customer does not match the account.");
        if (!string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal)) throw new InvalidOperationException("Subscription plan does not match the request.");
        if (s.State == null || s.State.ToString() == "pending" || s.State.ToString() == "failed_to_create") throw new BillingPendingException();
        return ToDto(s);
    }
}
