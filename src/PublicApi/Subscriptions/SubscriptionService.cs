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

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record PlansDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);

public sealed class BillingPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }

public sealed class SubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 100;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext db)
        => (_client, _settings, _db) = (client, settings, db);

    public async Task<PlansDto> PlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = PageSize, IncludeArchived = false
            }, cancellationToken: ct);
            plans.AddRange(items.Select(x => x.Product).Where(x => !string.IsNullOrWhiteSpace(x.Handle) && x.ArchivedAt == null)
                .Select(x => new PlanDto(x.Handle!, x.Name, x.PriceInCents, x.Interval, x.IntervalUnit?.Value)));
            if (items.Count < PageSize) return new PlansDto(plans, false);
        }
        return new PlansDto(plans, true);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> MineAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(user.Id), ct);
        if (customer == null) return Array.Empty<SubscriptionDto>();
        if (customer.Id is not int customerId) throw new BillingPendingException();
        var subscriptions = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return subscriptions.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)).ToArray();
    }

    public async Task<SubscriptionDto> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await PlansAsync(ct);
        if (plans.Truncated || !plans.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) throw new InvalidPlanException();
        var customer = await EnsureCustomerAsync(user, ct);
        if (customer.Id is not int customerId) throw new BillingPendingException();
        var reference = Reference("subscription", user.Id, handle);
        var priorClaim = await _db.BillingWriteClaims.AsNoTracking().SingleOrDefaultAsync(x => x.Key == reference, ct);
        if (priorClaim != null && !priorClaim.Completed) throw new BillingPendingException();
        var existing = await FindSubscriptionAsync(reference, ct);
        if (existing != null) return ToOwnedDto(existing, customerId);

        var claim = new BillingWriteClaim { Key = reference, Kind = "subscription", Reference = reference };
        if (!await TryClaimAsync(claim, ct))
        {
            existing = await FindSubscriptionAsync(reference, ct);
            return existing != null ? ToOwnedDto(existing, customerId) : throw new BillingPendingException();
        }

        try
        {
            // Keep the bounded provider write independent of the HTTP disconnect token.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customerId, Reference = reference, PaymentCollectionMethod = CollectionMethod.Remittance } }
            }, NoRetry, deadline.Token);
            var subscription = result.Subscription ?? throw new BillingPendingException();
            var dto = ToOwnedDto(subscription, customerId);
            claim.Completed = true;
            await _db.SaveChangesAsync(CancellationToken.None);
            return dto;
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await ReleaseAsync(claim);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingPendingException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                existing = await FindSubscriptionAsync(reference, recovery.Token);
                if (existing != null)
                {
                    var dto = ToOwnedDto(existing, customerId);
                    claim.Completed = true;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return dto;
                }
            }
            catch (SdkException) { }
            catch (OperationCanceledException) { }
            throw new BillingPendingException();
        }
    }

    private async Task<Customer> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        var customer = await FindCustomerAsync(reference, ct);
        if (customer != null) return customer;
        var claim = new BillingWriteClaim { Key = reference, Kind = "customer", Reference = reference };
        if (!await TryClaimAsync(claim, ct))
            return await FindCustomerAsync(reference, ct) ?? throw new BillingPendingException();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = user.UserName ?? "Customer", LastName = "Customer", Email = user.Email ?? user.UserName ?? throw new InvalidOperationException("User has no email."), Reference = reference } }
            }, NoRetry, deadline.Token);
            customer = response.Customer;
            if (customer.Id == null) throw new BillingPendingException();
            claim.Completed = true;
            await _db.SaveChangesAsync(CancellationToken.None);
            return customer;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A previously created customer may have won outside this database.
            customer = await FindCustomerAsync(reference, CancellationToken.None);
            if (customer != null) { claim.Completed = true; await _db.SaveChangesAsync(CancellationToken.None); return customer; }
            await ReleaseAsync(claim);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingPendingException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                customer = await FindCustomerAsync(reference, recovery.Token);
                if (customer != null) { claim.Completed = true; await _db.SaveChangesAsync(CancellationToken.None); return customer; }
            }
            catch (SdkException) { }
            catch (OperationCanceledException) { }
            throw new BillingPendingException();
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try { return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    internal async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try { return (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription; }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<bool> TryClaimAsync(BillingWriteClaim claim, CancellationToken ct)
    {
        try { _db.BillingWriteClaims.Add(claim); await _db.SaveChangesAsync(ct); return true; }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingWriteClaims.AsNoTracking().AnyAsync(x => x.Key == claim.Key, ct)) return false;
            throw;
        }
    }

    private async Task ReleaseAsync(BillingWriteClaim claim) { _db.BillingWriteClaims.Remove(claim); await _db.SaveChangesAsync(CancellationToken.None); }
    private string CustomerReference(string id) => Reference("customer", id, "");
    private string Reference(string kind, string id, string handle)
    {
        var site = string.IsNullOrWhiteSpace(_settings.BaseUrl) ? _settings.Subdomain : _settings.BaseUrl;
        return "eshop-" + kind + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(site + "\n" + id + "\n" + handle))).ToLowerInvariant();
    }
    private static SubscriptionDto ToOwnedDto(Subscription subscription, int customerId)
    {
        if (subscription.Customer?.Id != customerId || !IsSettled(subscription)) throw new BillingPendingException();
        return ToDto(subscription);
    }
    internal static bool IsSettled(Subscription subscription) => subscription.Id != null && subscription.State != null && subscription.State != SubscriptionState.Pending && subscription.State != SubscriptionState.Assessing && subscription.State != SubscriptionState.FailedToCreate;
    private static SubscriptionDto ToDto(Subscription subscription) => new(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents, subscription.Currency, subscription.State?.Value, subscription.CurrentPeriodEndsAt);
}
