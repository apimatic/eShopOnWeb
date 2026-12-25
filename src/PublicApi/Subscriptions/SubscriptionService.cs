using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, string? Currency, int? Interval, string? IntervalUnit);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, string? State, DateTimeOffset? NextBillingDate);
public sealed class BillingPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }

public sealed class SubscriptionService
{
    private const int PageSize = 200;
    private const int PageLimit = 100;
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;
    private readonly ILogger<SubscriptionService> _log;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings,
        AppIdentityDbContext db, ILogger<SubscriptionService> log)
    {
        _client = client;
        _settings = settings;
        _db = db;
        _log = log;
    }

    public async Task<PlanListDto> Plans(CancellationToken ct)
    {
        var currency = (await _client.Sites.ReadSite(cancellationToken: ct)).Site.Currency;
        var result = new List<PlanDto>();
        for (var page = 1; page <= PageLimit; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                    IncludeArchived = false
                }, cancellationToken: ct);
            result.AddRange(items.Select(x => x.Product)
                .Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new PlanDto(p.Handle!, p.Name, p.PriceInCents, currency, p.Interval, p.IntervalUnit?.Value)));
            if (items.Count < PageSize) return new PlanListDto(result, false);
        }
        return new PlanListDto(result, true);
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string productHandle, CancellationToken ct)
    {
        var plans = await Plans(ct);
        // A partial list is not sufficient to establish the set of offered products.
        if (plans.Truncated) throw new BillingPendingException();
        var plan = plans.Plans.SingleOrDefault(p => p.Handle == productHandle);
        if (plan == null) throw new InvalidPlanException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("An account email is required.");
        var customerId = await EnsureCustomer(user, ct);

        var (claim, owner) = await Claim(user.Id + ":subscription:" + plan.Handle, user.Id, ct);
        if (!owner)
        {
            var existing = await FindSubscription(claim.Reference, ct);
            if (existing == null) throw new BillingPendingException();
            await Record(claim, existing.Id, ct);
            return ToDto(existing);
        }

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle, CustomerId = customerId, Reference = claim.Reference,
                        PaymentCollectionMethod = CollectionMethod.Remittance
                    }
                }
            }, cancellationToken: ct);
            var subscription = response.Subscription ?? throw new InvalidOperationException("Provider returned no subscription.");
            await Record(claim, subscription.Id, ct);
            return ToDto(subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await Release(claim);
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Subscription creation outcome requires reconciliation ({ExceptionType}).", ex.GetType().Name);
            try
            {
                var found = await FindSubscription(claim.Reference, CancellationToken.None);
                if (found != null)
                {
                    await Record(claim, found.Id, CancellationToken.None);
                    return ToDto(found);
                }
            }
            catch (Exception reconcileError)
            {
                _log.LogWarning("Subscription reconciliation failed ({ExceptionType}).", reconcileError.GetType().Name);
            }
            throw new BillingPendingException();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var claim = await _db.BillingClaims.FindAsync(new object[] { user.Id + ":customer" }, ct);
        if (claim == null) return Array.Empty<SubscriptionDto>();
        var id = claim.RemoteId;
        if (id == null)
        {
            var customer = await FindCustomer(claim.Reference, ct);
            if (customer?.Id == null) throw new BillingPendingException();
            await Record(claim, customer.Id, ct);
            id = customer.Id;
        }
        var subscriptions = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = id.Value }, cancellationToken: ct);
        return subscriptions.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)).ToArray();
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var (claim, owner) = await Claim(user.Id + ":customer", user.Id, ct);
        if (!owner)
        {
            if (claim.RemoteId.HasValue) return claim.RemoteId.Value;
            var existing = await FindCustomer(claim.Reference, ct);
            if (existing?.Id == null) throw new BillingPendingException();
            await Record(claim, existing.Id, ct);
            return existing.Id.Value;
        }

        try
        {
            var result = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = "eShop", LastName = "Customer", Email = user.Email!, Reference = claim.Reference
                    }
                }
            }, cancellationToken: ct);
            var id = result.Customer.Id ?? throw new InvalidOperationException("Provider returned no customer ID.");
            await Record(claim, id, ct);
            return id;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await Release(claim);
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Customer creation outcome requires reconciliation ({ExceptionType}).", ex.GetType().Name);
            try
            {
                var found = await FindCustomer(claim.Reference, CancellationToken.None);
                if (found?.Id != null)
                {
                    await Record(claim, found.Id, CancellationToken.None);
                    return found.Id.Value;
                }
            }
            catch (Exception reconcileError)
            {
                _log.LogWarning("Customer reconciliation failed ({ExceptionType}).", reconcileError.GetType().Name);
            }
            throw new BillingPendingException();
        }
    }

    private async Task<(BillingClaim Claim, bool Owner)> Claim(string id, string userId, CancellationToken ct)
    {
        var prior = await _db.BillingClaims.FindAsync(new object[] { id }, ct);
        if (prior != null) return (prior, false);
        var claim = new BillingClaim { Id = id, UserId = userId, Reference = Guid.NewGuid().ToString("N") };
        _db.BillingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (claim, true);
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.BillingClaims.FindAsync(new object[] { id }, ct);
            if (existing == null) throw;
            return (existing, false);
        }
    }

    private async Task Record(BillingClaim claim, int? id, CancellationToken ct)
    {
        if (!id.HasValue) throw new InvalidOperationException("Provider returned no record ID.");
        claim.RemoteId = id;
        await _db.SaveChangesAsync(ct);
    }

    private async Task Release(BillingClaim claim)
    {
        _db.BillingClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private static SubscriptionDto ToDto(Subscription s) =>
        new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency,
            s.State?.Value, s.CurrentPeriodEndsAt);
}
