using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Maxio is the billing system of record. This service fronts every SDK call: it owns
/// the total timeout budget, translates SDK failures, reconciles ambiguous writes by
/// the deterministic reference they were sent with, and takes owned claim rows before
/// a write so a double-click cannot reach the provider twice.
/// </summary>
public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private const int MaxPageSize = 200;
    private static readonly TimeSpan PlanReadBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MySubscriptionsBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions NoRetryWrite = new() { MaxRetries = 0 };
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserGates = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        MaxioSettings settings,
        CatalogContext db,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings;
        _db = db;
        _logger = logger;
    }

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken) =>
        WithDeadline(ListPlansCoreAsync, cancellationToken, PlanReadBudget);

    public Task<SubscriptionDto> SubscribeAsync(
        string userId,
        string userEmail,
        string? requestedPlanHandle,
        CancellationToken cancellationToken)
    {
        var gate = UserGates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        return WithDeadline(async ct =>
        {
            await gate.WaitAsync(ct);
            try
            {
                return await SubscribeCoreAsync(userId, userEmail, requestedPlanHandle, ct);
            }
            finally
            {
                gate.Release();
            }
        }, cancellationToken, SubscribeBudget);
    }

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken) =>
        WithDeadline(ct => ListMySubscriptionsCoreAsync(userId, ct), cancellationToken, MySubscriptionsBudget);

    // ---- reads ------------------------------------------------------------------

    private async Task<SubscriptionPlanList> ListPlansCoreAsync(CancellationToken ct)
    {
        var result = new SubscriptionPlanList();
        IReadOnlyList<ProductResponse> products;
        try
        {
            products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = 1,
                    PerPage = MaxPageSize
                },
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            throw Translate(ex, "ListProductsForProductFamily");
        }

        foreach (var item in products)
        {
            var product = item.Product;
            if (product?.Handle is null)
            {
                continue;
            }

            result.Plans.Add(new SubscriptionPlanDto
            {
                Handle = product.Handle,
                Name = product.Name ?? product.Handle,
                Price = ToPrice(product.PriceInCents),
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit?.ToString(),
                RequiresPaymentMethod = product.RequireCreditCard ?? false
            });
        }

        // The operation returns no total and no "has more" flag; hitting its cap is
        // the only signal available, so surface it to the caller rather than hiding it.
        result.MayBeTruncated = products.Count == MaxPageSize;
        _logger.LogInformation(
            "Loaded {PlanCount} subscription plans for family handle {FamilyHandle} (may be truncated: {MayBeTruncated})",
            result.Plans.Count, _settings.ProductFamilyHandle, result.MayBeTruncated);
        return result;
    }

    private async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsCoreAsync(string userId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), ct);
        if (customer?.Id is null)
        {
            // A user who has never subscribed has no Maxio customer yet; that is an
            // empty account view, not an error.
            return Array.Empty<SubscriptionDto>();
        }

        IReadOnlyList<SubscriptionResponse> responses;
        try
        {
            responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value },
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            throw Translate(ex, "ListCustomerSubscriptions");
        }

        var subscriptions = new List<SubscriptionDto>();
        foreach (var response in responses)
        {
            var mapped = MapSubscription(response?.Subscription);
            if (mapped is not null)
            {
                subscriptions.Add(mapped);
            }
        }

        _logger.LogInformation(
            "Loaded {SubscriptionCount} subscriptions for user {UserId} (Maxio customer {CustomerId})",
            subscriptions.Count, userId, customer.Id.Value);
        return subscriptions;
    }

    // ---- subscribe --------------------------------------------------------------

    private async Task<SubscriptionDto> SubscribeCoreAsync(
        string userId,
        string userEmail,
        string? requestedPlanHandle,
        CancellationToken ct)
    {
        // CROSS-OPERATION INVARIANT: a plan is offered only if Maxio returned it for
        // the configured family. This is also where the catalog-driven default comes
        // from — no plan handle is hard-coded in the build.
        var plans = await ListPlansCoreAsync(ct);
        if (plans.Plans.Count == 0)
        {
            throw new BillingException(502, "CatalogUnavailable",
                "No subscription plans are available for the configured product family.");
        }

        var handle = string.IsNullOrWhiteSpace(requestedPlanHandle)
            ? DefaultPlanHandle(plans.Plans)
            : requestedPlanHandle.Trim();
        if (plans.Plans.All(p => !string.Equals(p.Handle, handle, StringComparison.Ordinal)))
        {
            throw new BillingException(400, "InvalidPlan",
                "The requested plan is not offered for this store.");
        }

        var customerId = await EnsureCustomerAsync(userId, userEmail, ct);
        var subscriptionReference = SubscriptionReference(userId, handle);
        var subscription = await EnsureSubscriptionAsync(userId, handle, subscriptionReference, customerId, ct);

        _logger.LogInformation(
            "Subscription confirmed: user {UserId}, plan {PlanHandle}, Maxio customer {CustomerId}, subscription {SubscriptionId}, state {State}, next billing {NextBillingDate}",
            userId, handle, customerId, subscription.Id, subscription.State, subscription.NextBillingDate);
        return subscription;
    }

    private async Task<int> EnsureCustomerAsync(string userId, string userEmail, CancellationToken ct)
    {
        var claim = await _db.MaxioCustomerClaims.FindAsync(new object[] { userId }, ct);
        if (claim is null)
        {
            claim = new MaxioCustomerClaim
            {
                UserId = userId,
                State = ClaimStates.Pending,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            if (!await TryClaimAsync(_db.MaxioCustomerClaims, claim, ct))
            {
                claim = await _db.MaxioCustomerClaims.FindAsync(new object[] { userId }, ct)
                    ?? throw new BillingException(409, "DuplicateRequest",
                        "Another subscription request for this user is already in progress.");
            }
        }

        if (claim.State == ClaimStates.Completed && claim.MaxioCustomerId.HasValue)
        {
            return claim.MaxioCustomerId.Value;
        }

        var reference = CustomerReference(userId);
        var customer = claim.State == ClaimStates.Unknown
            ? null
            : await FindCustomerAsync(reference, ct);

        if (customer?.Id is null)
        {
            try
            {
                customer = await CreateCustomerAsync(reference, userEmail, ct);
            }
            catch (ApiException<CreateCustomerError> ex)
            {
                // A 422 can mean the customer already exists under this reference;
                // re-read before deciding this is a real failure.
                customer = await FindCustomerAsync(reference, ct);
                if (customer?.Id is null)
                {
                    await ReleaseClaimAsync(_db.MaxioCustomerClaims, claim, ct);
                    throw Translate(ex, "CreateCustomer");
                }
            }
            catch (Exception ex) when (ex is SdkConnectionException or SdkTimeoutException)
            {
                // The POST may have landed even though no answer arrived: settle by
                // re-reading the reference instead of reporting a definite failure.
                customer = await FindCustomerAsync(reference, ct);
                if (customer?.Id is null)
                {
                    claim.State = ClaimStates.Unknown;
                    claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    throw Translate(ex, "CreateCustomer");
                }
                _logger.LogWarning(
                    "CreateCustomer connection failed for user {UserId} but the customer was found on reconciliation",
                    userId);
            }
            catch (Exception ex)
            {
                await ReleaseClaimAsync(_db.MaxioCustomerClaims, claim, ct);
                throw Translate(ex, "CreateCustomer");
            }
        }

        if (customer?.Id is null)
        {
            await ReleaseClaimAsync(_db.MaxioCustomerClaims, claim, ct);
            throw new BillingException(502, "CustomerUnavailable", "The Maxio customer could not be resolved.");
        }

        claim.MaxioCustomerId = customer.Id;
        claim.State = ClaimStates.Completed;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return customer.Id.Value;
    }

    private async Task<SubscriptionDto> EnsureSubscriptionAsync(
        string userId,
        string planHandle,
        string subscriptionReference,
        int customerId,
        CancellationToken ct)
    {
        var claim = await _db.SubscriptionClaims.FindAsync(new object[] { userId, planHandle }, ct);
        if (claim is null)
        {
            claim = new SubscriptionClaim
            {
                UserId = userId,
                PlanHandle = planHandle,
                State = ClaimStates.Pending,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            if (!await TryClaimAsync(_db.SubscriptionClaims, claim, ct))
            {
                claim = await _db.SubscriptionClaims.FindAsync(new object[] { userId, planHandle }, ct)
                    ?? throw new BillingException(409, "DuplicateRequest",
                        "Another subscription request for this plan is already in progress.");
            }
        }

        var existing = claim.State != ClaimStates.Completed
            ? await FindSubscriptionAsync(subscriptionReference, ct)
            : null;

        if (existing is null && claim.State == ClaimStates.Completed && claim.MaxioSubscriptionId.HasValue)
        {
            existing = await FindSubscriptionAsync(subscriptionReference, ct);
        }

        if (existing is null)
        {
            try
            {
                existing = await CreateSubscriptionAsync(subscriptionReference, planHandle, customerId, ct);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                if (ex.Error.TryGetErrorListResponseModel(out var errorModel))
                {
                    _logger.LogWarning(
                        "Maxio rejected subscription {Reference} with {Errors}",
                        subscriptionReference, string.Join("; ", errorModel.Errors));
                }
                existing = await FindSubscriptionAsync(subscriptionReference, ct);
                if (existing is null)
                {
                    await ReleaseClaimAsync(_db.SubscriptionClaims, claim, ct);
                    throw Translate(ex, "CreateSubscription");
                }
            }
            catch (Exception ex) when (ex is SdkConnectionException or SdkTimeoutException)
            {
                existing = await FindSubscriptionAsync(subscriptionReference, ct);
                if (existing is null)
                {
                    claim.State = ClaimStates.Unknown;
                    claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    throw Translate(ex, "CreateSubscription");
                }
                _logger.LogWarning(
                    "CreateSubscription connection failed for user {UserId} but the subscription was found on reconciliation",
                    userId);
            }
            catch (Exception ex)
            {
                await ReleaseClaimAsync(_db.SubscriptionClaims, claim, ct);
                throw Translate(ex, "CreateSubscription");
            }
        }

        if (existing?.Subscription is null)
        {
            await ReleaseClaimAsync(_db.SubscriptionClaims, claim, ct);
            throw new BillingException(502, "SubscriptionUnavailable", "The Maxio subscription could not be resolved.");
        }

        claim.MaxioSubscriptionId = existing.Subscription.Id;
        claim.State = ClaimStates.Completed;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return MapSubscription(existing.Subscription)!;
    }

    // ---- SDK calls --------------------------------------------------------------

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex)
        {
            throw Translate(ex, "ReadCustomerByReference");
        }
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var body = new CreateCustomerRequest
        {
            Customer = new CreateCustomer
            {
                FirstName = "eShop",
                LastName = "Shopper",
                Email = email,
                Reference = reference
            }
        };

        // Typed ApiException<CreateCustomerError> is intentionally left for the
        // caller's reconciliation catch; every other failure is translated here.
        var response = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest { Body = body },
            requestOptions: NoRetryWrite,
            cancellationToken: ct);
        return response.Customer;
    }

    private async Task<SubscriptionResponse?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
        }
        catch (ApiException<FindSubscriptionError> ex)
            when (ex.StatusCode == HttpStatusCode.NotFound || ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (Exception ex)
        {
            throw Translate(ex, "FindSubscription");
        }
    }

    private async Task<SubscriptionResponse> CreateSubscriptionAsync(
        string reference,
        string planHandle,
        int customerId,
        CancellationToken ct)
    {
        var body = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscription
            {
                ProductHandle = planHandle,
                CustomerId = customerId,
                Reference = reference,
                // No card capture / 3-DS: invoice the balance for manual remittance.
                // The SDK documents remittance as valid for Relationship Invoicing sites.
                PaymentCollectionMethod = CollectionMethod.Remittance
            }
        };

        // Typed ApiException<CreateSubscriptionError> is intentionally left for the
        // caller's reconciliation catch; every other failure is translated there too.
        return await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest { Body = body },
            requestOptions: NoRetryWrite,
            cancellationToken: ct);
    }

    // ---- claims, mapping, errors ------------------------------------------------

    private async Task<bool> TryClaimAsync<T>(DbSet<T> set, T claim, CancellationToken ct) where T : class
    {
        try
        {
            set.Add(claim);
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // A primary-key conflict is the rejection that stops the second caller.
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogInformation(ex, "Duplicate subscription claim was refused by the owned store");
            return false;
        }
    }

    private async Task ReleaseClaimAsync<T>(DbSet<T> set, T claim, CancellationToken ct) where T : class
    {
        if (_db.Entry(claim).State != EntityState.Detached)
        {
            _db.Remove(claim);
            await _db.SaveChangesAsync(ct);
        }
    }

    private BillingException Translate(Exception ex, string operation)
    {
        var detail = Describe(ex);
        _logger.LogError(ex, "Maxio {Operation} failed: {Detail}", operation, detail);

        var status = ex switch
        {
            ApiException api when api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => 502,
            ApiException api when api.StatusCode == HttpStatusCode.TooManyRequests => 503,
            ApiException api when (int)api.StatusCode >= 400 && (int)api.StatusCode < 500 => (int)api.StatusCode,
            ApiException api when (int)api.StatusCode >= 500 => 502,
            SdkTimeoutException => 504,
            SdkConnectionException => 502,
            AuthSchemeException => 502,
            OperationCanceledException => 504,
            _ => 500
        };

        var code = status switch
        {
            400 => "ProviderRejectedRequest",
            404 => "ProviderNotFound",
            409 => "ProviderConflict",
            422 => "ProviderValidationFailed",
            502 or 503 or 504 => "ProviderUnavailable",
            _ => "ProviderError"
        };

        // The body deliberately contains no SDK type name, URL, credential or raw
        // provider message. Diagnostics keep those in the logs, not the response.
        return new BillingException(status, code,
            $"Maxio {operation} failed (status {status}). See the correlation id in the service log.",
            ex);
    }

    private static string Describe(Exception ex) => ex switch
    {
        ApiException<RawError> raw => $"HTTP {(int)raw.StatusCode}: {Trim(raw.Error.ReadAsString())}",
        ApiException api => $"HTTP {(int)api.StatusCode}",
        SdkTimeoutException timeout => $"timeout after {timeout.Timeout}",
        SdkConnectionException => "no usable response",
        AuthSchemeException => "credentials unavailable",
        _ => ex.GetType().Name
    };

    private static string Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }
        text = text.Replace('\r', ' ').Replace('\n', ' ');
        return text.Length <= 300 ? text : text.Substring(0, 300) + "...";
    }

    private static SubscriptionDto? MapSubscription(Subscription? subscription)
    {
        if (subscription is null)
        {
            return null;
        }

        return new SubscriptionDto
        {
            Id = subscription.Id ?? 0,
            Reference = subscription.Reference ?? string.Empty,
            State = subscription.State?.ToString() ?? string.Empty,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            Price = ToPrice(subscription.ProductPriceInCents),
            NextBillingDate = subscription.CurrentPeriodEndsAt,
            CustomerId = subscription.Customer?.Id ?? 0
        };
    }

    private static decimal ToPrice(long? cents) =>
        cents.HasValue ? cents.Value / 100m : 0m;

    /// <summary>
    /// Catalog-driven default: the highest-priced plan that can be subscribed to
    /// without a payment method. No plan handle is baked into the build, so a
    /// different catalog gets its own default automatically.
    /// </summary>
    private static string DefaultPlanHandle(IReadOnlyList<SubscriptionPlanDto> plans) =>
        plans.Where(p => !p.RequiresPaymentMethod)
             .OrderByDescending(p => p.Price)
             .Select(p => p.Handle)
             .FirstOrDefault() ?? plans[0].Handle;

    private static string CustomerReference(string userId) => $"eshop-user-{userId}";

    private static string SubscriptionReference(string userId, string planHandle) =>
        $"eshop-sub-{userId}-{planHandle}";

    private static async Task<T> WithDeadline<T>(
        Func<CancellationToken, Task<T>> work,
        CancellationToken requestAborted,
        TimeSpan budget)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(budget);
        return await work(cts.Token);
    }
}
