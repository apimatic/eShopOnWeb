using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Maxio-backed subscription billing. Maxio is the system of record; the local rows only
/// relate JWT identities to provider objects and hold in-flight operation claims.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int PageSize = 100;
    private const int MaxPages = 10;
    private const int WriteMaxRetries = 0;

    /// <summary>
    /// The seeded Pro plan is the preferred default, but only when the configured
    /// family actually offers it; otherwise the first offered plan is used.
    /// </summary>
    private const string DefaultPlanHandle = "eshop-pro";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        MaxioSettings settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings;
        _logger = logger;
    }

    public async Task<SubscriptionPlanListResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var response = new SubscriptionPlanListResponse();
        var (products, truncated) = await ListFamilyProductsAsync(cancellationToken);
        response.Plans.AddRange(products.Select(ToPlanDto));
        response.Truncated = truncated;
        return response;
    }

    public async Task<SubscriptionDetailResponse> SubscribeAsync(
        string userId, string email, string? planHandle, CancellationToken cancellationToken)
    {
        var (products, _) = await ListFamilyProductsAsync(cancellationToken);
        if (products.Count == 0)
        {
            throw new BillingProviderException(
                "No subscription plans are available for this store.", 404,
                new InvalidOperationException("The configured product family has no active products."));
        }

        ProductView selected;
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            // Prefer the known default when this catalog offers it; never assume its
            // numeric id, and stay portable to a differently seeded family.
            selected = products.FirstOrDefault(p =>
                string.Equals(p.Handle, DefaultPlanHandle, StringComparison.OrdinalIgnoreCase)) ?? products[0];
        }
        else
        {
            selected = products.FirstOrDefault(p =>
                string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingProviderException(
                    "The requested plan is not available.", 400,
                    new ArgumentException("Plan handle is not in the configured product family.", nameof(planHandle)));
        }

        // Confirm the handle and its price at the provider before enrolling.
        var productResponse = await GuardedAsync(
            ct => _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = selected.Handle },
                cancellationToken: ct),
            "read product by handle", cancellationToken);
        var confirmed = productResponse.Product;
        if (confirmed is not null && !string.IsNullOrWhiteSpace(confirmed.Handle))
        {
            selected = new ProductView(
                selected.Handle,
                confirmed.Name ?? selected.Name,
                confirmed.PriceInCents ?? selected.PriceInCents,
                confirmed.Interval ?? selected.Interval,
                confirmed.IntervalUnit?.Value ?? selected.IntervalUnit);
        }

        var subscriptionReference = MakeSubscriptionReference(userId, selected.Handle);
        var customerKey = "customer:" + userId;
        var subscriptionKey = "subscription:" + subscriptionReference;

        var replay = await ReplayCompletedClaimAsync(subscriptionKey, cancellationToken);
        if (replay is not null)
        {
            replay.AlreadySubscribed = true;
            return replay;
        }

        var existing = await _db.Subscriptions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.UserId == userId && s.PlanHandle == selected.Handle, cancellationToken);
        if (existing is not null)
        {
            return new SubscriptionDetailResponse
            {
                Subscription = new SubscriptionDto
                {
                    Id = existing.MaxioSubscriptionId,
                    Reference = existing.Reference,
                    PlanHandle = existing.PlanHandle,
                    PlanName = existing.PlanName,
                    PriceInCents = existing.PriceInCents,
                    State = existing.State,
                    NextBillingDate = existing.NextBillingDate,
                    NextAssessmentAt = existing.NextAssessmentAt
                },
                AlreadySubscribed = true
            };
        }

        var claims = await AcquireClaimsAsync(customerKey, subscriptionKey, cancellationToken);

        try
        {
            var customerId = await ResolveCustomerIdAsync(userId, email, cancellationToken);

            var (created, reconciled) = await CreateSubscriptionWithReconciliationAsync(
                customerId, selected.Handle, subscriptionReference, cancellationToken);

            var confirmedSubscription = await ReadSubscriptionWithFallbackAsync(
                created, cancellationToken);

            var dto = ToSubscriptionDto(confirmedSubscription);
            var response = new SubscriptionDetailResponse
            {
                Subscription = dto,
                AlreadySubscribed = reconciled
            };
            await RecordSuccessAsync(userId, customerId, dto, claims, response, cancellationToken);
            return response;
        }
        catch (Exception)
        {
            await ReleaseClaimsAsync(claims, cancellationToken);
            throw;
        }
    }

    public async Task<MySubscriptionListResponse> ListMySubscriptionsAsync(
        string userId, CancellationToken cancellationToken)
    {
        var response = new MySubscriptionListResponse();

        int customerId;
        try
        {
            var customer = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId },
                cancellationToken: cancellationToken);
            customerId = customer.Customer.Id
                ?? throw new BillingProviderException("The billing customer has no identifier.", 502,
                    new InvalidOperationException("Missing customer id in provider response."));
        }
        catch (Exception ex)
        {
            var outcome = Translate(ex, "read customer by reference");
            if (outcome.StatusCode == 404)
            {
                return response;
            }

            throw TranslateAndLog(ex, "read customer by reference", outcome);
        }

        var truncated = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await GuardedAsync(
                ct => _client.Subscriptions.ListSubscriptions(
                    new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PageSize },
                    cancellationToken: ct),
                "list subscriptions", cancellationToken);

            foreach (var item in items)
            {
                if (item.Subscription is not null)
                {
                    response.Subscriptions.Add(ToSubscriptionDto(item.Subscription));
                }
            }

            if (items.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                truncated = true;
            }
        }

        response.Truncated = truncated;
        return response;
    }

    private async Task<(List<ProductView> Products, bool Truncated)> ListFamilyProductsAsync(
        CancellationToken cancellationToken)
    {
        var products = new List<ProductView>();
        var truncated = false;
        var familyId = "handle:" + _settings.ProductFamilyHandle;

        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await GuardedAsync(
                ct => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: ct),
                "list products for product family", cancellationToken);

            foreach (var item in items)
            {
                var product = item.Product;
                if (product is null || product.ArchivedAt is not null ||
                    string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                products.Add(new ProductView(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.PriceInCents ?? 0,
                    product.Interval ?? 1,
                    product.IntervalUnit?.Value ?? "month"));
            }

            if (items.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                truncated = true;
            }
        }

        return (products, truncated);
    }

    private async Task<int> ResolveCustomerIdAsync(string userId, string email, CancellationToken cancellationToken)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId },
                cancellationToken: cancellationToken);
            return found.Customer.Id
                ?? throw new BillingProviderException("The billing customer has no identifier.", 502,
                    new InvalidOperationException("Missing customer id in provider response."));
        }
        catch (Exception ex)
        {
            var outcome = Translate(ex, "read customer by reference");
            if (outcome.StatusCode != 404)
            {
                throw TranslateAndLog(ex, "read customer by reference", outcome);
            }

            // No customer yet — create one below.
        }

        var writeOptions = new RequestOptions { MaxRetries = WriteMaxRetries };
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = "eShopOnWeb",
                            LastName = "Subscriber",
                            Email = email,
                            Reference = userId
                        }
                    }
                },
                writeOptions,
                cancellationToken);
            return created.Customer.Id
                ?? throw new BillingProviderException("The billing customer has no identifier.", 502,
                    new InvalidOperationException("Missing customer id in provider response."));
        }
        catch (Exception ex)
        {
            var outcome = Translate(ex, "create customer");
            if (IsAmbiguous(ex, outcome.StatusCode) || outcome.StatusCode == 422)
            {
                var reconciled = await TryReconcileCustomerAsync(userId, cancellationToken);
                if (reconciled is int id)
                {
                    _logger.LogWarning("Customer creation outcome was ambiguous; settled by reference.");
                    return id;
                }
            }

            throw TranslateAndLog(ex, "create customer", outcome);
        }
    }

    private async Task<int?> TryReconcileCustomerAsync(string userId, CancellationToken cancellationToken)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId },
                cancellationToken: cancellationToken);
            return found.Customer.Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Customer reconciliation by reference did not find a record.");
            return null;
        }
    }

    private async Task<(MaxioAdvancedBilling.Models.Subscription Subscription, bool Reconciled)> CreateSubscriptionWithReconciliationAsync(
        int customerId, string planHandle, string reference, CancellationToken cancellationToken)
    {
        var writeOptions = new RequestOptions { MaxRetries = WriteMaxRetries };
        try
        {
            var created = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = planHandle,
                            Reference = reference,
                            // No card capture / 3-DS in this flow: bill by invoice.
                            PaymentCollectionMethod = CollectionMethod.Invoice
                        }
                    }
                },
                writeOptions,
                cancellationToken);

            var subscription = created.Subscription
                ?? throw new BillingProviderException("The subscription response was empty.", 502,
                    new InvalidOperationException("Missing subscription in provider response."));
            return (subscription, false);
        }
        catch (Exception ex)
        {
            if (ex is ApiException<CreateSubscriptionError> validationError &&
                validationError.Error.TryGetErrorListResponseModel(out var errorList))
            {
                _logger.LogWarning("Maxio rejected the subscription: {Details}", string.Join("; ", errorList.Errors));
            }

            var outcome = Translate(ex, "create subscription");
            if (IsAmbiguous(ex, outcome.StatusCode) || outcome.StatusCode == 422)
            {
                var reconciled = await TryReconcileSubscriptionAsync(reference, cancellationToken);
                if (reconciled is not null)
                {
                    _logger.LogWarning("Subscription creation outcome was ambiguous; settled by reference.");
                    return (reconciled, true);
                }
            }

            throw TranslateAndLog(ex, "create subscription", outcome);
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> TryReconcileSubscriptionAsync(
        string reference, CancellationToken cancellationToken)
    {
        try
        {
            var found = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return found.Subscription;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Subscription reconciliation by reference did not find a record.");
            return null;
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription> ReadSubscriptionWithFallbackAsync(
        MaxioAdvancedBilling.Models.Subscription created, CancellationToken cancellationToken)
    {
        try
        {
            var id = created.Id
                ?? throw new BillingProviderException("The subscription has no identifier.", 502,
                    new InvalidOperationException("Missing subscription id in provider response."));
            var reread = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: cancellationToken);
            return reread.Subscription ?? created;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not re-read the new subscription; using the create response.");
            return created;
        }
    }

    private async Task<SubscriptionDetailResponse?> ReplayCompletedClaimAsync(
        string subscriptionKey, CancellationToken cancellationToken)
    {
        var claim = await _db.SubscriptionClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Key == subscriptionKey && c.Status == "completed", cancellationToken);
        if (claim?.ResultJson is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SubscriptionDetailResponse>(claim.ResultJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "A completed claim could not be replayed; falling back to provider state.");
            return null;
        }
    }

    private async Task<(SubscriptionClaim Customer, SubscriptionClaim Subscription)> AcquireClaimsAsync(
        string customerKey, string subscriptionKey, CancellationToken cancellationToken)
    {
        var keys = new[] { customerKey, subscriptionKey };
        var existing = await _db.SubscriptionClaims.AsNoTracking()
            .Where(c => keys.Contains(c.Key))
            .ToListAsync(cancellationToken);

        if (existing.Any(c => c.Status == "pending"))
        {
            throw new SubscriptionInProgressException(
                "A subscription request for this plan is already in progress. Try again shortly.");
        }

        // A completed customer claim is reusable: this shopper can subscribe to a
        // second plan. Only a pending claim for either key blocks a new operation.
        var existingByKey = existing.ToDictionary(c => c.Key);
        var now = DateTimeOffset.UtcNow;
        var customerClaim = existingByKey.TryGetValue(customerKey, out var completedCustomer)
            ? completedCustomer
            : new SubscriptionClaim(customerKey, now);
        var subscriptionClaim = existingByKey.TryGetValue(subscriptionKey, out var completedSubscription)
            ? completedSubscription
            : new SubscriptionClaim(subscriptionKey, now);

        foreach (var claim in new[] { customerClaim, subscriptionClaim })
        {
            if (!existingByKey.ContainsKey(claim.Key))
            {
                _db.SubscriptionClaims.Add(claim);
            }
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // SQL Server raises DbUpdateException; EF InMemory raises ArgumentException
            // on a duplicate primary key. Both mean the store refused the second claim.
            _logger.LogWarning(ex, "A concurrent subscribe claim was refused by the store.");
            throw new SubscriptionInProgressException(
                "A subscription request for this plan is already in progress. Try again shortly.");
        }

        return (customerClaim, subscriptionClaim);
    }

    private async Task RecordSuccessAsync(
        string userId,
        int customerId,
        SubscriptionDto dto,
        (SubscriptionClaim Customer, SubscriptionClaim Subscription) claims,
        SubscriptionDetailResponse response,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var local = await _db.Subscriptions.FirstOrDefaultAsync(
            s => s.UserId == userId && s.PlanHandle == dto.PlanHandle, cancellationToken);
        if (local is null)
        {
            _db.Subscriptions.Add(new Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate.Subscription(
                userId, customerId, dto.Id, dto.Reference, dto.PlanHandle, dto.PlanName,
                dto.PriceInCents, dto.State, dto.NextBillingDate, dto.NextAssessmentAt, now));
        }
        else
        {
            local.Update(dto.PlanName, dto.PriceInCents, dto.State, dto.NextBillingDate, dto.NextAssessmentAt, now);
        }

        claims.Customer.Complete(string.Empty, now);
        claims.Subscription.Complete(JsonSerializer.Serialize(response, JsonOptions), now);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseClaimsAsync(
        (SubscriptionClaim Customer, SubscriptionClaim Subscription) claims,
        CancellationToken cancellationToken)
    {
        try
        {
            _db.SubscriptionClaims.RemoveRange(claims.Customer, claims.Subscription);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release a subscribe claim after a failed provider call.");
        }
    }

    private async Task<T> GuardedAsync<T>(
        Func<CancellationToken, Task<T>> call, string operation, CancellationToken cancellationToken)
    {
        try
        {
            return await call(cancellationToken);
        }
        catch (Exception ex)
        {
            throw TranslateAndLog(ex, operation);
        }
    }

    private BillingProviderException TranslateAndLog(
        Exception ex, string operation, BillingProviderException? alreadyTranslated = null)
    {
        var outcome = alreadyTranslated ?? Translate(ex, operation);
        _logger.LogError(ex, "Maxio {Operation} failed.", operation);
        return outcome;
    }

    private static BillingProviderException Translate(Exception ex, string operation)
    {
        var (status, message) = ex switch
        {
            ApiException<ListProductsForProductFamilyError> e =>
                (StatusCode(e.StatusCode), "The subscription catalog could not be loaded."),
            ApiException<CreateCustomerError> e =>
                (StatusCode(e.StatusCode), "Maxio rejected the customer details."),
            ApiException<CreateSubscriptionError> e =>
                (StatusCode(e.StatusCode), "Maxio rejected the subscription request."),
            ApiException<FindSubscriptionError> e =>
                (StatusCode(e.StatusCode), "The subscription could not be looked up."),
            ApiException<RawError> e =>
                (StatusCode(e.StatusCode), "The billing provider rejected the request."),
            ResponseDeserializationException e =>
                (StatusCode(e.StatusCode), "The billing provider returned an unreadable response."),
            SdkTimeoutException =>
                (502, "The billing provider did not answer in time."),
            SdkConnectionException =>
                (502, "The billing provider is unavailable."),
            AuthSchemeException =>
                (502, "Billing provider credentials are not configured."),
            ApiException e =>
                (StatusCode(e.StatusCode), "The billing provider rejected the request."),
            SdkException =>
                (502, "The billing provider request failed."),
            OperationCanceledException => throw ex,
            _ => (500, "The subscription request could not be completed.")
        };

        return new BillingProviderException(message + $" (operation: {operation})", status, ex);
    }

    private static bool IsAmbiguous(Exception ex, int status) =>
        ex is SdkConnectionException || status is 408 or 425 or 429 or 503;

    private static int StatusCode(System.Net.HttpStatusCode status)
    {
        var code = (int)status;
        if (code is 401 or 403)
        {
            return 502;
        }

        if (code == 429)
        {
            return 503;
        }

        return code >= 400 && code < 500 ? code : 502;
    }

    private static string MakeSubscriptionReference(string userId, string planHandle) =>
        userId + ":" + planHandle;

    private static SubscriptionPlanDto ToPlanDto(ProductView product) => new()
    {
        Handle = product.Handle,
        Name = product.Name,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit
    };

    private static SubscriptionDto ToSubscriptionDto(MaxioAdvancedBilling.Models.Subscription subscription) => new()
    {
        Id = subscription.Id ?? 0,
        Reference = subscription.Reference ?? string.Empty,
        PlanHandle = subscription.Product?.Handle ?? subscription.NextProductHandle ?? string.Empty,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        State = subscription.State?.Value ?? "unknown",
        NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
        NextAssessmentAt = subscription.NextAssessmentAt
    };

    private sealed record ProductView(
        string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
}
