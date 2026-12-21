using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Services;

public sealed record SubscriberIdentity(string Reference, string Email, string FirstName, string LastName);

public sealed record SubscriptionPlanView(
    string? Handle,
    string? Name,
    long? PriceInCents,
    string? BillingInterval,
    int? PricePointId,
    bool RequiresPaymentMethod);

public sealed record SubscriptionPlansView(IReadOnlyList<SubscriptionPlanView> Plans, bool Truncated);

public sealed record SubscriptionView(
    int? Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingAt,
    string? Reference)
{
    public decimal Price => (PriceInCents ?? 0) / 100m;
}

public interface ISubscriptionService
{
    Task<SubscriptionPlansView> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken);
    Task<SubscriptionView> SubscribeAsync(Guid correlationId, SubscriberIdentity subscriber, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionView>> GetMySubscriptionsAsync(Guid correlationId, SubscriberIdentity subscriber, CancellationToken cancellationToken);
}

/// <summary>
/// Fronts every Maxio interaction for the subscription capability. All SDK calls go through
/// <see cref="Bounded"/> so one HTTP request has a single 30-second budget, and all writes are
/// preceded by a store-owned claim that the in-memory/SQL store enforces by primary key.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 5;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBilling.MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _context;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioAdvancedBilling.MaxioAdvancedBillingClient client,
        CatalogContext context,
        Microsoft.Extensions.Options.IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _context = context;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlansView> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken) =>
        await Bounded(async boundedToken =>
        {
            var (products, truncated) = await LoadPlansAsync(boundedToken);
            _logger.LogInformation("Subscription plans loaded for {CorrelationId}: {Count} plans, truncated={Truncated}",
                correlationId, products.Count, truncated);
            return new SubscriptionPlansView(products.Select(ToPlanView).ToList(), truncated);
        }, cancellationToken);

    public async Task<SubscriptionView> SubscribeAsync(
        Guid correlationId, SubscriberIdentity subscriber, string planHandle, CancellationToken cancellationToken) =>
        await Bounded(async boundedToken =>
        {
            var (products, _) = await LoadPlansAsync(boundedToken);
            var product = products.FirstOrDefault(p =>
                string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
            if (product?.Handle is null)
                throw SubscriptionException.InvalidPlan(planHandle);

            var customerId = await EnsureCustomerAsync(correlationId, subscriber, boundedToken);
            var reference = SubscriptionReference(subscriber.Reference, product.Handle);
            var subscription = await EnsureSubscriptionAsync(
                correlationId, customerId, product, reference, boundedToken);

            _logger.LogInformation(
                "Subscribed correlation={CorrelationId} customerId={CustomerId} subscriptionId={SubscriptionId} state={State}",
                correlationId, customerId, subscription.Id, StateText(subscription.State));
            return ToView(subscription);
        }, cancellationToken);

    public async Task<IReadOnlyList<SubscriptionView>> GetMySubscriptionsAsync(
        Guid correlationId, SubscriberIdentity subscriber, CancellationToken cancellationToken)
    {
        var customerKey = CustomerKey(subscriber.Reference);
        var claim = await _context.SubscriptionClaims.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == customerKey, cancellationToken);
        if (claim?.MaxioCustomerId is not int customerId)
            return Array.Empty<SubscriptionView>();

        return await Bounded(async boundedToken =>
        {
            try
            {
                var subscriptions = await _client.Customers.ListCustomerSubscriptions(
                    new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                    cancellationToken: boundedToken);
                return subscriptions.Where(x => x.Subscription is not null)
                    .Select(x => ToView(x.Subscription!)).ToList();
            }
            catch (ApiException<RawError> ex)
            {
                throw MapProviderFailure(ex.StatusCode, "list subscriptions", ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw MapDeserializationFailure(ex, "list subscriptions");
            }
            catch (SdkException ex)
            {
                throw SubscriptionException.ProviderUnavailable("list subscriptions", ex);
            }
        }, cancellationToken);
    }

    private async Task<(List<MaxioAdvancedBilling.Models.Product> Products, bool Truncated)> LoadPlansAsync(CancellationToken ct)
    {
        var familyId = _settings.ProductFamilyHandle.StartsWith("handle:", StringComparison.OrdinalIgnoreCase)
            ? _settings.ProductFamilyHandle
            : "handle:" + _settings.ProductFamilyHandle;

        var products = new List<MaxioAdvancedBilling.Models.Product>();
        var truncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse> pageResult;
            try
            {
                pageResult = await _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: ct);
            }
            catch (ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError> ex)
            {
                throw MapProviderFailure(ex.StatusCode, "list subscription plans", ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw MapDeserializationFailure(ex, "list subscription plans");
            }
            catch (SdkException ex)
            {
                throw SubscriptionException.ProviderUnavailable("list subscription plans", ex);
            }

            products.AddRange(pageResult.Select(x => x.Product));
            if (pageResult.Count < PageSize)
                return (products, false);
            if (page == MaxPages)
                truncated = true;
        }

        return (products, truncated);
    }

    private async Task<int> EnsureCustomerAsync(
        Guid correlationId, SubscriberIdentity subscriber, CancellationToken ct)
    {
        var key = CustomerKey(subscriber.Reference);
        var storedClaim = await _context.SubscriptionClaims.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == key, ct);
        if (storedClaim?.MaxioCustomerId is int storedId)
            return storedId;

        // Claims are process-local; Maxio is the system of record. Reconcile first so a
        // customer created before a restart is reused rather than duplicated.
        var existingCustomer = await TryReadCustomerAsync(subscriber.Reference, correlationId, ct);
        if (existingCustomer?.Id is int existingId)
        {
            if (storedClaim is null)
            {
                var discovered = SubscriptionClaim.ForCustomer(key, subscriber.Reference, DateTimeOffset.UtcNow);
                discovered.MarkActive(existingId, null, null, null, DateTimeOffset.UtcNow);
                DetachTrackedClaim(key);
                _context.SubscriptionClaims.Add(discovered);
                try { await _context.SaveChangesAsync(ct); }
                catch (Exception ex) when (IsDuplicateClaimFailure(ex)) { _context.Entry(discovered).State = EntityState.Detached; }
            }
            else
            {
                storedClaim.MarkActive(existingId, null, null, null, DateTimeOffset.UtcNow);
                _context.SubscriptionClaims.Update(storedClaim);
                await TrySaveAsync(ct);
            }
            return existingId;
        }

        var claim = SubscriptionClaim.ForCustomer(key, subscriber.Reference, DateTimeOffset.UtcNow);
        DetachTrackedClaim(key);
        _context.SubscriptionClaims.Add(claim);

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateClaimFailure(ex))
        {
            _context.Entry(claim).State = EntityState.Detached;
            var existing = await _context.SubscriptionClaims.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Key == key, ct);
            if (existing?.MaxioCustomerId is int knownId)
                return knownId;

            var reconciled = await ReconcileCustomerAsync(existing, subscriber.Reference, correlationId, ct);
            if (reconciled is not null)
                return reconciled.Value;
            throw SubscriptionException.InProgress("customer enrollment");
        }

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                    {
                        Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                        {
                            FirstName = subscriber.FirstName,
                            LastName = subscriber.LastName,
                            Email = subscriber.Email,
                            Reference = subscriber.Reference
                        }
                    }
                },
                // A POST must not be resent: the four retryable-on-any-method statuses
                // could otherwise create two Maxio customers.
                new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 },
                ct);

            var id = response.Customer.Id
                ?? throw SubscriptionException.ProviderUnavailable("create the customer");
            claim.MarkActive(id, null, null, null, DateTimeOffset.UtcNow);
            await _context.SaveChangesAsync(ct);
            return id;
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> ex)
        {
            _logger.LogWarning("Maxio refused customer creation for {CorrelationId} (HTTP {Status}): {Details}",
                correlationId, (int)ex.StatusCode, DescribeCustomerError(ex.Error));
            await ReleaseClaimAsync(claim, ct);
            throw MapProviderFailure(ex.StatusCode, "create the customer", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // A malformed 2xx means the write may have landed: settle by reference before failing.
            var found = await TryReadCustomerAsync(subscriber.Reference, correlationId, ct);
            if (found?.Id is int id)
            {
                claim.MarkActive(id, null, null, null, DateTimeOffset.UtcNow);
                await TrySaveAsync(ct);
                return id;
            }
            await ReleaseClaimAsync(claim, ct);
            throw MapDeserializationFailure(ex, "create the customer");
        }
        catch (SdkTimeoutException ex)
        {
            var found = await TryReadCustomerAsync(subscriber.Reference, correlationId, ct);
            if (found?.Id is int id)
            {
                claim.MarkActive(id, null, null, null, DateTimeOffset.UtcNow);
                await TrySaveAsync(ct);
                return id;
            }
            claim.MarkUnknown(DateTimeOffset.UtcNow);
            await TrySaveAsync(ct);
            throw SubscriptionException.ProviderUnavailable("create the customer", ex);
        }
        catch (SdkConnectionException ex)
        {
            var found = await TryReadCustomerAsync(subscriber.Reference, correlationId, ct);
            if (found?.Id is int id)
            {
                claim.MarkActive(id, null, null, null, DateTimeOffset.UtcNow);
                await TrySaveAsync(ct);
                return id;
            }
            claim.MarkUnknown(DateTimeOffset.UtcNow);
            await TrySaveAsync(ct);
            throw SubscriptionException.ProviderUnavailable("create the customer", ex);
        }
        catch (SdkException ex)
        {
            await ReleaseClaimAsync(claim, ct);
            throw SubscriptionException.ProviderUnavailable("create the customer", ex);
        }
    }

    private async Task<int?> ReconcileCustomerAsync(
        SubscriptionClaim? existing, string reference, Guid correlationId, CancellationToken ct)
    {
        var found = await TryReadCustomerAsync(reference, correlationId, ct);
        if (found?.Id is not int id)
            return null;

        if (existing is not null)
        {
            existing.MarkActive(id, null, null, null, DateTimeOffset.UtcNow);
            await TrySaveAsync(ct);
        }
        return id;
    }

    private async Task<MaxioAdvancedBilling.Models.Customer?> TryReadCustomerAsync(
        string reference, Guid correlationId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogInformation("Customer reconciliation found no customer for {CorrelationId}", correlationId);
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw MapProviderFailure(ex.StatusCode, "reconcile the customer", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationFailure(ex, "reconcile the customer");
        }
        catch (SdkException ex)
        {
            throw SubscriptionException.ProviderUnavailable("reconcile the customer", ex);
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription> EnsureSubscriptionAsync(
        Guid correlationId,
        int customerId,
        MaxioAdvancedBilling.Models.Product plan,
        string reference,
        CancellationToken ct)
    {
        // The claim key is derived from the stable user reference, never from the Maxio id.
        var key = SubscriptionKeyFromReference(reference, plan.Handle!);
        var storedClaim = await _context.SubscriptionClaims.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == key, ct);
        if (storedClaim?.SubscriptionId is int storedId)
        {
            var stored = await TryFindSubscriptionAsync(reference, correlationId, ct);
            if (stored is not null)
                return stored;
        }

        // A previous process may already have enrolled this reference. Ask the system of record
        // before sending a second write; Maxio treats the reference as unique.
        var priorSubscription = await TryFindSubscriptionAsync(reference, correlationId, ct);
        if (priorSubscription is not null)
        {
            if (storedClaim is null)
            {
                var discovered = SubscriptionClaim.ForSubscription(key, reference, plan.Handle!, DateTimeOffset.UtcNow);
                RecordSubscription(discovered, priorSubscription);
                DetachTrackedClaim(key);
                _context.SubscriptionClaims.Add(discovered);
                try { await _context.SaveChangesAsync(ct); }
                catch (Exception ex) when (IsDuplicateClaimFailure(ex)) { _context.Entry(discovered).State = EntityState.Detached; }
            }
            else
            {
                RecordSubscription(storedClaim, priorSubscription);
                _context.SubscriptionClaims.Update(storedClaim);
                await TrySaveAsync(ct);
            }
            return priorSubscription;
        }

        var claim = SubscriptionClaim.ForSubscription(key, reference, plan.Handle!, DateTimeOffset.UtcNow);
        DetachTrackedClaim(key);
        _context.SubscriptionClaims.Add(claim);

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateClaimFailure(ex))
        {
            _context.Entry(claim).State = EntityState.Detached;
            var existing = await _context.SubscriptionClaims.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Key == key, ct);
            if (existing?.SubscriptionId is int knownId)
            {
                var known = await TryFindSubscriptionAsync(reference, correlationId, ct);
                if (known is not null)
                    return known;
            }
            var reconciled = await ReconcileSubscriptionAsync(existing, reference, correlationId, ct);
            if (reconciled is not null)
                return reconciled;
            throw SubscriptionException.InProgress("subscription enrollment");
        }

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                    {
                        Subscription = new MaxioAdvancedBilling.Models.CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = plan.Handle,
                            Reference = reference,
                            // No card is captured in this flow. The SDK documents 'invoice' as the
                            // non-automatic collection method for the Statements architecture.
                            PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice
                        }
                    }
                },
                new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 },
                ct);

            var subscription = response.Subscription
                ?? throw SubscriptionException.ProviderUnavailable("create the subscription");
            claim.MarkActive(subscription.Id ?? 0, StateText(subscription.State), subscription.ProductPriceInCents,
                subscription.NextAssessmentAt, DateTimeOffset.UtcNow);
            await _context.SaveChangesAsync(ct);
            return subscription;
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
        {
            _logger.LogWarning("Maxio refused subscription creation for {CorrelationId} (HTTP {Status}): {Details}",
                correlationId, (int)ex.StatusCode, DescribeSubscriptionError(ex.Error));
            await ReleaseClaimAsync(claim, ct);
            throw MapProviderFailure(ex.StatusCode, "create the subscription", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var found = await TryFindSubscriptionAsync(reference, correlationId, ct);
            if (found is not null)
            {
                claim.MarkActive(found.Id ?? 0, StateText(found.State), found.ProductPriceInCents,
                    found.NextAssessmentAt, DateTimeOffset.UtcNow);
                await TrySaveAsync(ct);
                return found;
            }
            await ReleaseClaimAsync(claim, ct);
            throw MapDeserializationFailure(ex, "create the subscription");
        }
        catch (SdkTimeoutException ex)
        {
            var found = await TryFindSubscriptionAsync(reference, correlationId, ct);
            if (found is not null)
            {
                claim.MarkActive(found.Id ?? 0, StateText(found.State), found.ProductPriceInCents,
                    found.NextAssessmentAt, DateTimeOffset.UtcNow);
                await TrySaveAsync(ct);
                return found;
            }
            claim.MarkUnknown(DateTimeOffset.UtcNow);
            await TrySaveAsync(ct);
            throw SubscriptionException.ProviderUnavailable("create the subscription", ex);
        }
        catch (SdkConnectionException ex)
        {
            var found = await TryFindSubscriptionAsync(reference, correlationId, ct);
            if (found is not null)
            {
                claim.MarkActive(found.Id ?? 0, StateText(found.State), found.ProductPriceInCents,
                    found.NextAssessmentAt, DateTimeOffset.UtcNow);
                await TrySaveAsync(ct);
                return found;
            }
            claim.MarkUnknown(DateTimeOffset.UtcNow);
            await TrySaveAsync(ct);
            throw SubscriptionException.ProviderUnavailable("create the subscription", ex);
        }
        catch (SdkException ex)
        {
            await ReleaseClaimAsync(claim, ct);
            throw SubscriptionException.ProviderUnavailable("create the subscription", ex);
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> ReconcileSubscriptionAsync(
        SubscriptionClaim? existing, string reference, Guid correlationId, CancellationToken ct)
    {
        var found = await TryFindSubscriptionAsync(reference, correlationId, ct);
        if (found is not null && existing is not null)
        {
            existing.MarkActive(found.Id ?? 0, StateText(found.State), found.ProductPriceInCents,
                found.NextAssessmentAt, DateTimeOffset.UtcNow);
            await TrySaveAsync(ct);
        }
        return found;
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> TryFindSubscriptionAsync(
        string reference, Guid correlationId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError> ex)
            when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogInformation("Subscription reconciliation found no subscription for {CorrelationId}", correlationId);
            return null;
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError> ex)
        {
            throw MapProviderFailure(ex.StatusCode, "reconcile the subscription", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationFailure(ex, "reconcile the subscription");
        }
        catch (SdkException ex)
        {
            throw SubscriptionException.ProviderUnavailable("reconcile the subscription", ex);
        }
    }

    // The relational provider raises DbUpdateException; the in-memory provider used in this
    // reference app raises ArgumentException from its key dictionary. Both mean "claim taken".
    private static bool IsDuplicateClaimFailure(Exception ex) =>
        ex is DbUpdateException ||
        (ex is ArgumentException && ex.Message.Contains("same key", StringComparison.OrdinalIgnoreCase));

    private void DetachTrackedClaim(string key)
    {
        var tracked = _context.ChangeTracker.Entries<SubscriptionClaim>()
            .FirstOrDefault(e => e.Entity.Key == key);
        if (tracked is not null)
            tracked.State = EntityState.Detached;
    }

    private async Task ReleaseClaimAsync(SubscriptionClaim claim, CancellationToken ct)
    {
        _context.SubscriptionClaims.Remove(claim);
        await TrySaveAsync(ct);
    }

    private async Task TrySaveAsync(CancellationToken ct)
    {
        try { await _context.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) { _logger.LogWarning(ex, "Could not persist subscription claim state."); }
    }

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw SubscriptionException.ProviderUnavailable("complete the billing request within the time budget", ex);
        }
    }

    private static SubscriptionException MapProviderFailure(HttpStatusCode status, string action, Exception inner) =>
        status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                SubscriptionException.ProviderUnavailable(action, inner), // our credential, not the caller's
            HttpStatusCode.TooManyRequests =>
                new SubscriptionException("The billing provider is busy. Retry shortly.", HttpStatusCode.ServiceUnavailable, inner),
            _ when (status >= HttpStatusCode.BadRequest && status < HttpStatusCode.InternalServerError) =>
                SubscriptionException.ProviderRejected(status),
            _ => SubscriptionException.ProviderUnavailable(action, inner)
        };

    private static SubscriptionException MapDeserializationFailure(ResponseDeserializationException ex, string action)
    {
        // An unreadable error body keeps the provider's rejection status; an unreadable 2xx is unknown.
        var status = ex.StatusCode;
        if (status >= HttpStatusCode.BadRequest && status < HttpStatusCode.InternalServerError)
            return SubscriptionException.ProviderRejected(status);
        return SubscriptionException.ProviderUnavailable(action, ex);
    }

    private static string DescribeCustomerError(MaxioAdvancedBilling.Errors.CreateCustomerError error)
    {
        if (error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is not null)
        {
            return Truncate(model.Errors.Match(
                onCustomerError: c => c.Customer ?? "customer error",
                onListOfString: list => string.Join("; ", list),
                otherwise: _ => "unknown error body"));
        }
        return error.TryGetRawError(out var raw) ? Truncate(raw.ReadAsString()) : "no details";
    }

    private static string DescribeSubscriptionError(MaxioAdvancedBilling.Errors.CreateSubscriptionError error)
    {
        if (error.TryGetErrorListResponseModel(out var model))
            return Truncate(string.Join("; ", model.Errors));
        return error.TryGetRawError(out var raw) ? Truncate(raw.ReadAsString()) : "no details";
    }

    private static void RecordSubscription(SubscriptionClaim claim, MaxioAdvancedBilling.Models.Subscription subscription) =>
        claim.MarkActive(subscription.Id ?? 0, StateText(subscription.State), subscription.ProductPriceInCents,
            subscription.NextAssessmentAt, DateTimeOffset.UtcNow);

    private static string Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "no details";
        return value.Length <= 500 ? value : value[..500];
    }

    private static SubscriptionPlanView ToPlanView(MaxioAdvancedBilling.Models.Product p) =>
        new(p.Handle, p.Name, p.PriceInCents,
            p.IntervalUnit is not null ? $"{p.Interval} {p.IntervalUnit.Value}" : null,
            p.DefaultProductPricePointId, p.RequireCreditCard ?? false);

    private static SubscriptionView ToView(MaxioAdvancedBilling.Models.Subscription s) =>
        new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents,
            StateText(s.State), s.NextAssessmentAt, s.Reference);

    private static string? StateText(MaxioAdvancedBilling.Models.Enums.SubscriptionState? state) => state?.Value;

    private static string CustomerKey(string reference) => "eshop-user:" + reference;

    private static string SubscriptionKeyFromReference(string subscriptionReference, string planHandle) =>
        "eshop-sub:" + subscriptionReference + ":" + planHandle;

    private static string SubscriptionReference(string subscriberReference, string planHandle)
    {
        var material = subscriberReference + "\n" + planHandle;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)))
            .ToLowerInvariant()[..32];
        return "eshop-" + hash;
    }
}
