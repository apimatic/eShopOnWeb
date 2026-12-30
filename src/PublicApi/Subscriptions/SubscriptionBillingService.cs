using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record PlansDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);

public sealed class BillingConflictException : Exception
{
    public BillingConflictException(string message) : base(message) { }
}

public sealed class SubscriptionBillingService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly ILogger<SubscriptionBillingService> _logger;
    private static readonly RequestOptions NoWriteRetry = new() { MaxRetries = 0 };

    public SubscriptionBillingService(MaxioAdvancedBillingClient client, MaxioSettings settings,
        CatalogContext db, ILogger<SubscriptionBillingService> logger)
    {
        _client = client; _settings = settings; _db = db; _logger = logger;
    }

    public async Task<PlansDto> GetPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        const int pageSize = 200;
        for (var page = 1; page <= 100; page++)
        {
            var results = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page, PerPage = pageSize }, cancellationToken: ct);
            plans.AddRange(results.Select(x => x.Product)
                .Where(x => x.ArchivedAt == null && !string.IsNullOrWhiteSpace(x.Handle))
                .Select(x => new PlanDto(x.Handle!, x.Name, x.PriceInCents, x.Interval, x.IntervalUnit?.Value)));
            if (results.Count < pageSize) return new PlansDto(plans, false);
        }
        return new PlansDto(plans, true);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(user), ct);
        if (customer == null) return Array.Empty<SubscriptionDto>();
        var id = customer.Id ?? throw new InvalidOperationException("Maxio returned a customer without an ID.");
        var subscriptions = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = id }, cancellationToken: ct);
        return subscriptions.Select(x => ToDto(x.Subscription ?? throw new InvalidOperationException("Maxio returned an empty subscription."))).ToArray();
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 150)
            throw new ArgumentException("A valid plan handle is required.");
        var available = await GetPlans(ct);
        if (available.Truncated) throw new BillingConflictException("The plan catalog is incomplete; try again later.");
        if (!available.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
            throw new ArgumentException("The selected plan is not available.");

        var customer = await EnsureCustomer(user, ct);
        var customerId = customer.Id ?? throw new InvalidOperationException("Maxio returned a customer without an ID.");
        var reference = SubscriptionReference(user, handle);
        var existing = await FindSubscription(reference, ct);
        if (existing != null) return Owned(existing, customerId);

        var claim = "subscription:" + reference;
        if (!await TryClaim(claim, ct))
        {
            existing = await FindSubscription(reference, ct);
            if (existing != null) return Owned(existing, customerId);
            throw new BillingConflictException("This subscription is being processed or its outcome is being reconciled.");
        }
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription
                { ProductHandle = handle, CustomerId = customerId, Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance } }
            }, NoWriteRetry, ct);
            return Owned(response.Subscription ?? throw new InvalidOperationException("Maxio returned an empty subscription."), customerId);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            _logger.LogWarning("Maxio rejected the subscription request with status 422.");
            using var reconcile = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var found = await FindSubscription(reference, reconcile.Token);
            if (found != null) return Owned(found, customerId);
            throw new BillingConflictException("The subscription outcome is pending reconciliation. No second request was sent.");
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException || ex is InvalidOperationException)
        {
            _logger.LogWarning("Subscription write has an uncertain outcome; reconciling by reference.");
            using var reconcile = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var found = await FindSubscription(reference, reconcile.Token);
            if (found != null) return Owned(found, customerId);
            // 422 can represent an initiated authentication flow, so do not blindly resend.
            throw new BillingConflictException("The subscription outcome is pending reconciliation. No second request was sent.");
        }
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var existing = await FindCustomer(reference, ct);
        if (existing != null) return existing;
        var claim = "customer:" + reference;
        if (!await TryClaim(claim, ct))
        {
            existing = await FindCustomer(reference, ct);
            return existing ?? throw new BillingConflictException("Customer setup is being processed or reconciled.");
        }
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            await ReleaseClaim(claim);
            throw new ArgumentException("Your account needs an email address before subscribing.");
        }
        try
        {
            return (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer
                { FirstName = "eShop", LastName = "Customer", Email = user.Email, Reference = reference } }
            }, NoWriteRetry, ct)).Customer;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            using var reconcile = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var found = await FindCustomer(reference, reconcile.Token);
            if (found != null) return found;
            await ReleaseClaim(claim);
            throw;
        }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException)
        {
            _logger.LogWarning("Customer write has an uncertain outcome; reconciling by reference.");
            using var reconcile = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await FindCustomer(reference, reconcile.Token) ??
                throw new BillingConflictException("The customer setup outcome is pending reconciliation. No second request was sent.");
        }
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try { return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return response.Subscription ?? throw new InvalidOperationException("Maxio returned an empty subscription lookup.");
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<bool> TryClaim(string id, CancellationToken ct)
    {
        var entry = new BillingClaim { Id = id };
        try
        {
            _db.BillingClaims.Add(entry);
            await _db.SaveChangesAsync(ct);
            _db.Entry(entry).State = EntityState.Detached;
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.ChangeTracker.Clear();
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(c => c.Id == id, ct)) return false;
            throw;
        }
    }

    private async Task ReleaseClaim(string id)
    {
        var claim = await _db.BillingClaims.FindAsync(id);
        if (claim != null) { _db.BillingClaims.Remove(claim); await _db.SaveChangesAsync(); }
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-" + user.Id;
    private static string SubscriptionReference(ApplicationUser user, string handle) => CustomerReference(user) + "-" + handle;
    private static SubscriptionDto Owned(Subscription subscription, int customerId)
    {
        if (subscription.Customer?.Id != customerId) throw new BillingConflictException("The subscription could not be associated with this account.");
        return ToDto(subscription);
    }
    private static SubscriptionDto ToDto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents, s.Currency, s.State?.Value, s.CurrentPeriodEndsAt,
        s.PaymentCollectionMethod?.Value);
}
