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
using MaxioAdvancedBilling.Core.Configuration;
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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public sealed record PlansDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public sealed record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);

public sealed class SubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 20;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext db, ILogger<SubscriptionService> logger)
        => (_client, _settings, _db, _logger) = (client, settings, db, logger);

    private static async Task<T> Call<T>(Func<CancellationToken, Task<T>> action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        return await action(timeout.Token);
    }

    public async Task<PlansDto> Plans()
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await Call(ct => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = PageSize, IncludeArchived = false }, cancellationToken: ct));
            plans.AddRange(products.Select(x => x.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new PlanDto(p.Handle!, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value)));
            if (products.Count < PageSize) return new PlansDto(plans, false);
        }
        return new PlansDto(plans, true);
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;
    private static string CustomerClaimId(ApplicationUser user) => "customer:" + user.Id;
    private static string SubscriptionClaimId(ApplicationUser user, string plan) => "subscription:" + user.Id + ":" + plan;
    private static string SubscriptionReference(ApplicationUser user, string plan) =>
        "eshop-sub-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.Id + "\n" + plan))).ToLowerInvariant();

    private async Task<Customer?> FindCustomer(ApplicationUser user)
    {
        try
        {
            return (await Call(ct => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = CustomerReference(user) }, cancellationToken: ct))).Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<(BillingClaim Claim, bool Acquired)> Claim(string id, string reference)
    {
        var claim = new BillingClaim { Id = id, Reference = reference };
        try
        {
            _db.BillingClaims.Add(claim);
            await _db.SaveChangesAsync();
            return (claim, true);
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException || ex is InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.BillingClaims.SingleOrDefaultAsync(x => x.Id == id);
            if (existing == null) throw;
            return (existing, false);
        }
    }

    private async Task<int?> EnsureCustomer(ApplicationUser user)
    {
        var existing = await FindCustomer(user);
        if (existing?.Id is int existingId) return existingId;
        var (claim, acquired) = await Claim(CustomerClaimId(user), CustomerReference(user));
        if (!acquired) return (await FindCustomer(user))?.Id;
        try { existing = await FindCustomer(user); }
        catch
        {
            _db.BillingClaims.Remove(claim);
            await _db.SaveChangesAsync();
            throw;
        }
        if (existing?.Id is int foundId)
        {
            claim.ProviderId = foundId;
            await _db.SaveChangesAsync();
            return foundId;
        }
        try
        {
            var response = await Call(ct => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = "eShop", LastName = "Customer", Email = user.Email!, Reference = claim.Reference } }
            }, NoRetry, ct));
            claim.ProviderId = response.Customer.Id;
            await _db.SaveChangesAsync();
            return claim.ProviderId;
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            _logger.LogWarning("Customer creation did not complete normally; reconciling the provider outcome.");
            Customer? found;
            try
            {
                found = await FindCustomer(user);
            }
            catch (Exception readError) when (readError is SdkException || readError is OperationCanceledException) { return null; }
            if (found?.Id is int id) { claim.ProviderId = id; await _db.SaveChangesAsync(); return id; }
            if (ex is ApiException<CreateCustomerError> { StatusCode: HttpStatusCode.UnprocessableEntity })
            {
                _db.BillingClaims.Remove(claim);
                await _db.SaveChangesAsync();
                throw;
            }
            return null;
        }
    }

    private async Task<IReadOnlyList<SubscriptionResponse>> CustomerSubscriptions(int customerId) =>
        await Call(ct => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));

    private static SubscriptionDto Map(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents, s.Currency, s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt, s.PaymentCollectionMethod?.Value);

    public async Task<IReadOnlyList<SubscriptionDto>> Mine(ApplicationUser user)
    {
        var customer = await FindCustomer(user);
        if (customer?.Id is not int id) return Array.Empty<SubscriptionDto>();
        return (await CustomerSubscriptions(id)).Where(x => x.Subscription != null).Select(x => Map(x.Subscription!)).ToList();
    }

    // A null result means the provider outcome is still unknown and the claim must remain in place.
    public async Task<SubscriptionDto?> Subscribe(ApplicationUser user, string handle)
    {
        var plans = await Plans();
        if (plans.Truncated) throw new InvalidOperationException("The plan list is incomplete; enrollment is unavailable.");
        if (!plans.Plans.Any(p => p.Handle == handle)) throw new ArgumentException("The selected plan is not available.");
        var customerId = await EnsureCustomer(user);
        if (customerId == null) return null;

        var (claim, acquired) = await Claim(SubscriptionClaimId(user, handle), SubscriptionReference(user, handle));
        Subscription? existing;
        try { existing = (await CustomerSubscriptions(customerId.Value)).Select(x => x.Subscription).FirstOrDefault(s => s?.Reference == claim.Reference); }
        catch
        {
            if (acquired) { _db.BillingClaims.Remove(claim); await _db.SaveChangesAsync(); }
            throw;
        }
        if (existing != null) { claim.ProviderId = existing.Id; await _db.SaveChangesAsync(); return Map(existing); }
        if (!acquired) return null;

        try
        {
            var response = await Call(ct => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customerId, Reference = claim.Reference, PaymentCollectionMethod = CollectionMethod.Remittance } }
            }, NoRetry, ct));
            if (response.Subscription == null) return null;
            claim.ProviderId = response.Subscription.Id;
            await _db.SaveChangesAsync();
            return Map(response.Subscription);
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            _logger.LogWarning("Subscription creation did not complete normally; reconciling the provider outcome.");
            Subscription? found;
            try
            {
                found = (await CustomerSubscriptions(customerId.Value)).Select(x => x.Subscription).FirstOrDefault(s => s?.Reference == claim.Reference);
            }
            catch (Exception readError) when (readError is SdkException || readError is OperationCanceledException) { return null; }
            if (found != null) { claim.ProviderId = found.Id; await _db.SaveChangesAsync(); return Map(found); }
            if (ex is ApiException<CreateSubscriptionError> { StatusCode: HttpStatusCode.UnprocessableEntity })
            {
                _db.BillingClaims.Remove(claim);
                await _db.SaveChangesAsync();
                throw;
            }
            return null;
        }
    }
}
