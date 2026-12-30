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
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record PlansResult(IReadOnlyList<PlanDto> Plans, bool Truncated, string PaymentCollectionMethod = "remittance");
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod, long? BalanceInCents);
public record EnrollmentResult(SubscriptionDto? Subscription, bool Pending);

public sealed class SubscriptionService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly AppIdentityDbContext _db;
    private readonly ILogger<SubscriptionService> _logger;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings,
        AppIdentityDbContext db, ILogger<SubscriptionService> logger)
        => (_client, _settings, _db, _logger) = (client, settings, db, logger);

    public async Task<PlansResult> Plans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= 50; page++)
        {
            var results = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + _settings.ProductFamilyHandle, Page = page, PerPage = 200 }, cancellationToken: ct);
            plans.AddRange(results.Select(x => x.Product).Where(x => x.ArchivedAt == null && !string.IsNullOrWhiteSpace(x.Handle))
                .Select(x => new PlanDto(x.Handle!, x.Name, x.PriceInCents, x.Interval, x.IntervalUnit?.Value)));
            if (results.Count < 200) return new PlansResult(plans, false);
        }
        return new PlansResult(plans, true);
    }

    public async Task<EnrollmentResult> Enroll(ApplicationUser user, string handle, CancellationToken ct)
    {
        var available = await Plans(ct);
        if (available.Truncated) throw new InvalidOperationException("The plan catalog is incomplete.");
        if (!available.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
            throw new InvalidPlanException();

        var customer = await EnsureCustomer(user, ct);
        if (customer?.Id == null) return new EnrollmentResult(null, true);

        var reference = SubscriptionReference(user.Id, handle);
        var existing = await FindSubscription(reference, ct);
        if (existing != null) return FromProvider(existing);
        if (!await TryClaim(reference, ct))
        {
            existing = await FindSubscription(reference, ct);
            return existing == null ? new EnrollmentResult(null, true) : FromProvider(existing);
        }
        try
        {
            // Do not cancel an in-flight billing write when the browser disconnects.
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription
                {
                    CustomerId = customer.Id, ProductHandle = handle, Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                } }
            }, NoRetry, CancellationToken.None);
            var subscription = response.Subscription ?? throw new InvalidOperationException("Provider returned an empty subscription.");
            if (subscription.Id == null) throw new InvalidOperationException("Provider returned a subscription without an ID.");
            await RecordClaim(reference, subscription.Id);
            return FromProvider(subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await ReleaseClaim(reference);
            throw;
        }
        catch (Exception ex) when (ex is SdkException || ex is InvalidOperationException)
        {
            _logger.LogWarning("Subscription creation outcome uncertain; reconciling reference. Failure: {Failure}", ex.GetType().Name);
            var recovered = await ReconcileSubscription(reference);
            return recovered == null ? new EnrollmentResult(null, true) : FromProvider(recovered);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(user.Id), ct);
        if (customer?.Id == null) return Array.Empty<SubscriptionDto>();
        var subscriptions = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest
        { CustomerId = customer.Id.Value }, cancellationToken: ct);
        return subscriptions.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)).ToArray();
    }

    private async Task<Customer?> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        var customer = await FindCustomer(reference, ct);
        if (customer?.Id != null) return customer;
        if (!await TryClaim(reference, ct)) return await FindCustomer(reference, ct);
        try
        {
            var result = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer
                {
                    FirstName = user.UserName ?? "Shopper", LastName = "Shopper",
                    Email = user.Email ?? throw new InvalidOperationException("User has no email."), Reference = reference
                } }
            }, NoRetry, CancellationToken.None);
            customer = result.Customer;
            if (customer.Id == null) throw new InvalidOperationException("Provider returned a customer without an ID.");
            await RecordClaim(reference, customer.Id);
            return customer;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A unique-reference conflict may mean an earlier attempt succeeded.
            Customer? recovered;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                recovered = await FindCustomer(reference, cts.Token);
            }
            catch (Exception lookupError) when (lookupError is SdkException || lookupError is OperationCanceledException)
            {
                return null;
            }
            if (recovered?.Id != null) { await RecordClaim(reference, recovered.Id); return recovered; }
            await ReleaseClaim(reference);
            throw;
        }
        catch (Exception ex) when (ex is SdkException || ex is InvalidOperationException)
        {
            _logger.LogWarning("Customer creation outcome uncertain; reconciling reference. Failure: {Failure}", ex.GetType().Name);
            return await ReconcileCustomer(reference);
        }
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

    private async Task<Customer?> ReconcileCustomer(string reference)
    {
        try { using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)); var value = await FindCustomer(reference, cts.Token); if (value?.Id != null) await RecordClaim(reference, value.Id); return value; }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException) { return null; }
    }

    private async Task<Subscription?> ReconcileSubscription(string reference)
    {
        try { using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)); var value = await FindSubscription(reference, cts.Token); if (value?.Id != null) await RecordClaim(reference, value.Id); return value; }
        catch (Exception ex) when (ex is SdkException || ex is OperationCanceledException) { return null; }
    }

    private async Task<bool> TryClaim(string reference, CancellationToken ct)
    {
        foreach (var entry in _db.ChangeTracker.Entries<BillingClaim>().Where(x => x.Entity.Id == reference).ToArray())
            entry.State = EntityState.Detached;
        try
        {
            _db.BillingClaims.Add(new BillingClaim { Id = reference });
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.ChangeTracker.Clear();
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(x => x.Id == reference, ct)) return false;
            throw;
        }
    }

    private async Task RecordClaim(string reference, int? id)
    {
        var claim = await _db.BillingClaims.FindAsync(reference);
        if (claim != null) { claim.ProviderId = id; await _db.SaveChangesAsync(); }
    }

    private async Task ReleaseClaim(string reference)
    {
        var claim = await _db.BillingClaims.FindAsync(reference);
        if (claim != null) { _db.BillingClaims.Remove(claim); await _db.SaveChangesAsync(); }
    }

    private static string CustomerReference(string userId) => "eshop-c-" + userId;
    private static string SubscriptionReference(string userId, string handle) => "eshop-s-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId + "\n" + handle))).ToLowerInvariant();
    private static EnrollmentResult FromProvider(Subscription subscription) =>
        subscription.State == SubscriptionState.Pending || subscription.State == SubscriptionState.Assessing
            ? new EnrollmentResult(null, true) : new EnrollmentResult(ToDto(subscription), false);
    private static SubscriptionDto ToDto(Subscription x) => new(x.Id, x.Product?.Handle, x.Product?.Name,
        x.ProductPriceInCents, x.Currency, x.State?.Value, x.NextAssessmentAt, x.PaymentCollectionMethod?.Value, x.BalanceInCents);
}

public sealed class InvalidPlanException : Exception { }
