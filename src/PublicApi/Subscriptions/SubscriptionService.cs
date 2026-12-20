using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Maxio-facing application service. Every provider call goes through the bounded,
/// translated helpers below; no SDK exception or SDK request body reaches a caller.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int MaxPages = 5;
    private const int PageSize = 200;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionService> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<SubscriptionPlanList> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = LinkedBudget(cancellationToken);
        return await GetPlansCoreAsync(budget.Token);
    }

    public async Task<SubscriptionDetails> SubscribeAsync(
        string userKey,
        string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userKey))
            throw new SubscriptionGatewayException("A signed-in user is required.", SubscriptionFailureKind.InvalidRequest);
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionGatewayException("A plan handle is required.", SubscriptionFailureKind.InvalidRequest);

        using var budget = LinkedBudget(cancellationToken);
        var token = budget.Token;

        var customerId = await EnsureCustomerAsync(userKey, token);
        return await EnsureSubscriptionAsync(userKey, planHandle, customerId, token);
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(
        string userKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userKey))
            throw new SubscriptionGatewayException("A signed-in user is required.", SubscriptionFailureKind.InvalidRequest);

        using var budget = LinkedBudget(cancellationToken);
        var token = budget.Token;
        var result = new List<SubscriptionDetails>();
        var seen = new HashSet<int>();

        // Our own claims are authoritative for subscriptions this application created,
        // even if Maxio's customer-subscription index does not show them yet.
        var claims = await _db.SubscriptionClaims
            .AsNoTracking()
            .Where(c => c.UserKey == userKey && c.PlanHandle != null)
            .ToListAsync(token);

        foreach (var claim in claims)
        {
            SubscriptionResponse? response = null;
            try
            {
                if (claim.MaxioSubscriptionId is int id)
                    response = await TryReadSubscriptionAsync(id, token);
                else
                    response = await CallAllowNotFoundAsync(
                        t => _client.Subscriptions.FindSubscription(
                            new FindSubscriptionRequest { Reference = SubscriptionReference(userKey, claim.PlanHandle!) },
                            cancellationToken: t),
                        token);
            }
            catch (SubscriptionGatewayException ex)
            {
                _logger.LogWarning(ex, "Could not read a claimed Maxio subscription for a subscriber.");
            }

            var details = ToDetails(response);
            if (details is not null && seen.Add(details.Id))
                result.Add(details);
        }

        var customerId = await FindCustomerIdAsync(userKey, token);
        if (customerId is not null)
        {
            var response = await CallAsync(
                t => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                    cancellationToken: t),
                token);

            foreach (var item in response)
            {
                var details = ToDetails(item);
                if (details is not null && seen.Add(details.Id))
                    result.Add(details);
            }
        }

        return result;
    }

    // --- Browse -----------------------------------------------------------------

    private async Task<SubscriptionPlanList> GetPlansCoreAsync(CancellationToken token)
    {
        var products = new List<ProductResponse>();
        var truncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await CallAsync(
                t => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: t),
                token);

            products.AddRange(batch);
            if (batch.Count < PageSize)
                break;
            if (page == MaxPages)
                truncated = true;
        }

        var plans = new List<SubscriptionPlan>(products.Count);
        foreach (var product in products)
        {
            var handle = product.Product.Handle;
            if (string.IsNullOrWhiteSpace(handle))
                continue;
            if (product.Product.ArchivedAt is not null)
                continue;

            var (points, pointsTruncated) = await ListPricePointsAsync(handle!, token);
            truncated |= pointsTruncated;
            var selected = SelectPricePoint(product.Product, points);

            plans.Add(new SubscriptionPlan(
                handle!,
                product.Product.Name ?? handle!,
                ToPrice(selected?.PriceInCents ?? product.Product.PriceInCents),
                product.Product.Interval,
                product.Product.IntervalUnit?.Value,
                selected?.Handle,
                selected?.Id));
        }

        _logger.LogInformation("Maxio plan browse returned {PlanCount} plans (truncated: {Truncated}).", plans.Count, truncated);
        return new SubscriptionPlanList(plans, truncated);
    }

    private async Task<(IReadOnlyList<ProductPricePoint> Points, bool Truncated)> ListPricePointsAsync(
        string planHandle,
        CancellationToken token)
    {
        var points = new List<ProductPricePoint>();
        var truncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await CallAsync(
                t => _client.ProductPricePoints.ListProductPricePoints(
                    new ListProductPricePointsRequest
                    {
                        ProductId = ProductId.String("handle:" + planHandle),
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: t),
                token);

            points.AddRange(response.PricePoints);
            if (response.PricePoints.Count < PageSize)
                break;
            if (page == MaxPages)
                truncated = true;
        }

        return (points, truncated);
    }

    private static ProductPricePoint? SelectPricePoint(Product product, IReadOnlyList<ProductPricePoint> points)
    {
        var candidates = points
            .Where(p => p.Id.HasValue && p.ArchivedAt is null)
            .ToList();
        if (candidates.Count == 0)
            return null;

        var preferredId = product.DefaultProductPricePointId ?? product.ProductPricePointId;
        return candidates.FirstOrDefault(p => p.Id == preferredId)
               ?? candidates.FirstOrDefault(p => p.Type?.Value == PricePointType.Default.Value)
               ?? candidates.FirstOrDefault(p => p.Type?.Value == PricePointType.Catalog.Value)
               ?? candidates.FirstOrDefault();
    }

    // --- Customer ----------------------------------------------------------------

    private async Task<int> EnsureCustomerAsync(string userKey, CancellationToken token)
    {
        var reference = CustomerReference(userKey);
        var key = CustomerClaimKey(userKey);
        var (claim, acquired) = await ClaimAsync(key, userKey, null, token);

        if (!acquired)
            return await ResolveExistingCustomerAsync(claim, reference, token);

        try
        {
            var existingId = await TryReadCustomerIdAsync(reference, token);
            int customerId;
            if (existingId is int found)
            {
                customerId = found;
            }
            else
            {
                // No customer exists yet: create exactly one, with a stable reference
                // so a lost response can be reconciled on the next attempt.
                var created = await CallAsync(
                    t => _client.Customers.CreateCustomer(
                        new CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = "eShop",
                                    LastName = "Subscriber",
                                    Email = userKey,
                                    Reference = reference
                                }
                            }
                        },
                        cancellationToken: t),
                    token);

                customerId = created.Customer.Id
                             ?? throw new SubscriptionGatewayException("Maxio did not return a customer id.", SubscriptionFailureKind.Unknown);
                _logger.LogInformation("Created Maxio customer {CustomerId} for a subscriber.", customerId);
            }

            claim.CompleteCustomer(customerId);
            await SaveClaimAsync(claim, token);
            return customerId;
        }
        catch (SubscriptionGatewayException ex) when (ex.Kind is SubscriptionFailureKind.Unavailable or SubscriptionFailureKind.Unknown)
        {
            var recovered = await RecoverCustomerIdAsync(reference, token);
            if (recovered is int id)
            {
                claim.CompleteCustomer(id);
                await SaveClaimAsync(claim, token);
                _logger.LogWarning("Recovered Maxio customer {CustomerId} after an uncertain create.", id);
                return id;
            }

            claim.MarkUnknown();
            await SaveClaimAsync(claim, CancellationToken.None);
            throw new SubscriptionGatewayException(
                "The Maxio customer could not be confirmed; retry after the provider is reachable.",
                SubscriptionFailureKind.Unknown,
                ex.ProviderStatusCode,
                ex);
        }
        catch
        {
            await ReleaseAsync(claim);
            throw;
        }
    }

    private async Task<int> ResolveExistingCustomerAsync(
        SubscriptionClaim claim,
        string reference,
        CancellationToken token)
    {
        if (claim.MaxioCustomerId is int known)
            return known;

        var recovered = await RecoverCustomerIdAsync(reference, token);
        if (recovered is int id)
        {
            claim.CompleteCustomer(id);
            await SaveClaimAsync(claim, token);
            return id;
        }

        if (claim.Status == SubscriptionClaim.Pending)
            throw new SubscriptionGatewayException(
                "Customer creation is already in progress; retry shortly.",
                SubscriptionFailureKind.Conflict);

        throw new SubscriptionGatewayException(
            "The Maxio customer outcome is unresolved; retry after the provider is reachable.",
            SubscriptionFailureKind.Unknown);
    }

    private async Task<int?> FindCustomerIdAsync(string userKey, CancellationToken token)
    {
        var claim = await _db.SubscriptionClaims
            .AsNoTracking()
            .SingleOrDefaultAsync(c => c.Key == CustomerClaimKey(userKey), token);
        if (claim?.MaxioCustomerId is int known)
            return known;

        return await RecoverCustomerIdAsync(CustomerReference(userKey), token);
    }

    private async Task<int?> RecoverCustomerIdAsync(string reference, CancellationToken token)
    {
        try
        {
            return await TryReadCustomerIdAsync(reference, token);
        }
        catch (SubscriptionGatewayException ex)
        {
            _logger.LogWarning(ex, "Could not reconcile a Maxio customer by reference; outcome remains unknown.");
            return null;
        }
    }

    private async Task<int?> TryReadCustomerIdAsync(string reference, CancellationToken token)
    {
        var response = await CallAllowNotFoundAsync(
            t => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: t),
            token);
        return response?.Customer?.Id;
    }

    // --- Subscription ------------------------------------------------------------

    private async Task<SubscriptionDetails> EnsureSubscriptionAsync(
        string userKey,
        string planHandle,
        int customerId,
        CancellationToken token)
    {
        var reference = SubscriptionReference(userKey, planHandle);
        var key = SubscriptionClaimKey(userKey, planHandle);
        var (claim, acquired) = await ClaimAsync(key, userKey, planHandle, token);

        if (!acquired)
            return await ResolveExistingSubscriptionAsync(claim, reference, token);

        try
        {
            SubscriptionResponse? fallback = null;
            var existingId = await TryFindSubscriptionIdAsync(reference, token);
            int subscriptionId;

            if (existingId is int found)
            {
                subscriptionId = found;
            }
            else
            {
                // The plan and its price point come from the same Maxio browse the
                // caller sees; a handle outside that catalog is never sent upstream.
                var plans = await GetPlansCoreAsync(token);
                var plan = plans.Plans.FirstOrDefault(p => p.Handle == planHandle)
                           ?? throw new SubscriptionGatewayException(
                               "That plan is not available in the configured Maxio product family.",
                               SubscriptionFailureKind.InvalidRequest);

                var created = await CallAsync(
                    t => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    ProductPricePointId = plan.PricePointId,
                                    CustomerId = customerId,
                                    Reference = reference,
                                    // The seeded plans do not require a card; invoice-style
                                    // remittance keeps creation independent of card capture.
                                    PaymentCollectionMethod = CollectionMethod.Remittance
                                }
                            }
                        },
                        cancellationToken: t),
                    token);

                fallback = created;
                subscriptionId = created.Subscription?.Id
                                 ?? throw new SubscriptionGatewayException("Maxio did not return a subscription id.", SubscriptionFailureKind.Unknown);
            }

            claim.CompleteSubscription(subscriptionId);
            await SaveClaimAsync(claim, token);
            _logger.LogInformation("Confirmed Maxio subscription {SubscriptionId} with state {State}.",
                subscriptionId,
                (await ToDetailsAsync(subscriptionId, fallback, token))?.State);

            return await ToDetailsAsync(subscriptionId, fallback, token)
                   ?? throw new SubscriptionGatewayException("Maxio did not return subscription details.", SubscriptionFailureKind.Unknown);
        }
        catch (SubscriptionGatewayException ex) when (ex.Kind is SubscriptionFailureKind.Unavailable or SubscriptionFailureKind.Unknown)
        {
            var recovered = await RecoverSubscriptionAsync(reference, token);
            if (recovered is not null)
            {
                var id = recovered.Subscription?.Id
                         ?? throw new SubscriptionGatewayException("Maxio did not return subscription details.", SubscriptionFailureKind.Unknown);
                claim.CompleteSubscription(id);
                await SaveClaimAsync(claim, token);
                _logger.LogWarning("Recovered Maxio subscription {SubscriptionId} after an uncertain create.", id);
                return ToDetails(recovered)
                       ?? throw new SubscriptionGatewayException("Maxio did not return subscription details.", SubscriptionFailureKind.Unknown);
            }

            claim.MarkUnknown();
            await SaveClaimAsync(claim, CancellationToken.None);
            throw new SubscriptionGatewayException(
                "The Maxio subscription could not be confirmed; retry after the provider is reachable.",
                SubscriptionFailureKind.Unknown,
                ex.ProviderStatusCode,
                ex);
        }
        catch
        {
            await ReleaseAsync(claim);
            throw;
        }
    }

    private async Task<SubscriptionDetails> ResolveExistingSubscriptionAsync(
        SubscriptionClaim claim,
        string reference,
        CancellationToken token)
    {
        if (claim.MaxioSubscriptionId is int known)
        {
            var knownResponse = await ToDetailsAsync(known, null, token);
            if (knownResponse is not null)
                return knownResponse;
        }

        var recovered = await RecoverSubscriptionAsync(reference, token);
        if (recovered is not null)
        {
            if (claim.MaxioSubscriptionId is null)
            {
                claim.CompleteSubscription(recovered.Subscription?.Id ?? 0);
                await SaveClaimAsync(claim, token);
            }
            return ToDetails(recovered)
                   ?? throw new SubscriptionGatewayException("Maxio did not return subscription details.", SubscriptionFailureKind.Unknown);
        }

        if (claim.Status == SubscriptionClaim.Pending)
            throw new SubscriptionGatewayException(
                "A subscription for this plan is already being created; retry shortly.",
                SubscriptionFailureKind.Conflict);

        throw new SubscriptionGatewayException(
            "The Maxio subscription outcome is unresolved; retry after the provider is reachable.",
            SubscriptionFailureKind.Unknown);
    }

    private async Task<SubscriptionResponse?> RecoverSubscriptionAsync(string reference, CancellationToken token)
    {
        try
        {
            return await CallAllowNotFoundAsync(
                t => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: t),
                token);
        }
        catch (SubscriptionGatewayException ex)
        {
            _logger.LogWarning(ex, "Could not reconcile a Maxio subscription by reference; outcome remains unknown.");
            return null;
        }
    }

    private async Task<int?> TryFindSubscriptionIdAsync(string reference, CancellationToken token)
    {
        var response = await RecoverSubscriptionAsync(reference, token);
        return response?.Subscription?.Id;
    }

    private async Task<SubscriptionResponse?> TryReadSubscriptionAsync(int subscriptionId, CancellationToken token)
    {
        return await CallAllowNotFoundAsync(
            t => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: t),
            token);
    }

    private async Task<SubscriptionDetails?> ToDetailsAsync(
        int subscriptionId,
        SubscriptionResponse? fallback,
        CancellationToken token)
    {
        SubscriptionResponse? response = null;
        try
        {
            response = await TryReadSubscriptionAsync(subscriptionId, token);
        }
        catch (SubscriptionGatewayException ex)
        {
            _logger.LogWarning(ex, "Could not refresh Maxio subscription {SubscriptionId}; using the create response.", subscriptionId);
        }

        return ToDetails(response ?? fallback);
    }

    private static SubscriptionDetails? ToDetails(SubscriptionResponse? response)
    {
        var subscription = response?.Subscription;
        if (subscription is null)
            return null;

        return new SubscriptionDetails(
            subscription.Id ?? 0,
            subscription.Reference ?? string.Empty,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            ToPrice(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents),
            subscription.State?.Value,
            subscription.CurrentPeriodEndsAt,
            subscription.ProductPricePointId);
    }

    // --- Claims ------------------------------------------------------------------

    private async Task<(SubscriptionClaim Claim, bool Acquired)> ClaimAsync(
        string key,
        string userKey,
        string? planHandle,
        CancellationToken token)
    {
        var existing = await _db.SubscriptionClaims
            .AsNoTracking()
            .SingleOrDefaultAsync(c => c.Key == key, token);
        if (existing is not null)
            return (existing, false);

        var claim = new SubscriptionClaim(key, userKey, planHandle);
        _db.SubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(token);
            return (claim, true);
        }
        catch (DbUpdateException)
        {
            // Another request won the primary-key race. Read its claim rather than
            // letting this caller reach the provider.
            _db.Entry(claim).State = EntityState.Detached;
            var winner = await _db.SubscriptionClaims
                .AsNoTracking()
                .SingleOrDefaultAsync(c => c.Key == key, token);
            if (winner is not null)
                return (winner, false);

            throw new SubscriptionGatewayException("A concurrent subscription claim could not be read.", SubscriptionFailureKind.Conflict);
        }
    }

    private async Task SaveClaimAsync(SubscriptionClaim claim, CancellationToken token)
    {
        _db.SubscriptionClaims.Update(claim);
        await _db.SaveChangesAsync(token);
    }

    private async Task ReleaseAsync(SubscriptionClaim claim)
    {
        var tracked = await _db.SubscriptionClaims.FindAsync(claim.Key);
        if (tracked is null)
            return;
        _db.SubscriptionClaims.Remove(tracked);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // --- SDK boundary ------------------------------------------------------------

    private async Task<T> CallAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        try
        {
            return await operation(token);
        }
        catch (Exception ex)
        {
            throw Translate(ex);
        }
    }

    private async Task<T?> CallAllowNotFoundAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken token) where T : class
    {
        try
        {
            return await operation(token);
        }
        catch (ResponseDeserializationException ex)
        {
            // An unreadable body is never an absence, even when it carries a 404.
            throw Translate(ex);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex)
        {
            throw Translate(ex);
        }
    }

    private SubscriptionGatewayException Translate(Exception ex)
    {
        switch (ex)
        {
            case OperationCanceledException:
                throw ex;
            case SubscriptionGatewayException own:
                return own;
            case ResponseDeserializationException malformed:
                _logger.LogError(malformed, "Maxio returned an unreadable response body for {Call}.", malformed.Method);
                return new SubscriptionGatewayException(
                    "The billing provider returned a response that could not be processed.",
                    malformed.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
                        ? SubscriptionFailureKind.InvalidRequest
                        : SubscriptionFailureKind.Unavailable,
                    (int?)malformed.StatusCode,
                    malformed);
            case ApiException api:
                _logger.LogError(api, "Maxio call {Call} failed with status {Status}.", api.Method, (int)api.StatusCode);
                if (api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    return new SubscriptionGatewayException("The billing provider is unavailable.", SubscriptionFailureKind.Unavailable, (int)api.StatusCode, api);
                if (api.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError)
                    return new SubscriptionGatewayException("The billing request was rejected by the provider.", SubscriptionFailureKind.InvalidRequest, (int)api.StatusCode, api);
                return new SubscriptionGatewayException("The billing provider is unavailable.", SubscriptionFailureKind.Unavailable, (int)api.StatusCode, api);
            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio credentials could not be applied.");
                return new SubscriptionGatewayException("The billing provider is unavailable.", SubscriptionFailureKind.Unavailable, null, auth);
            case SdkTimeoutException timeout:
                _logger.LogError(timeout, "Maxio call timed out after {Timeout}.", timeout.Timeout);
                return new SubscriptionGatewayException("The billing provider did not respond in time.", SubscriptionFailureKind.Unavailable, null, timeout);
            case SdkConnectionException connection:
                _logger.LogError(connection, "Maxio could not be reached.");
                return new SubscriptionGatewayException("The billing provider is unavailable.", SubscriptionFailureKind.Unavailable, null, connection);
            default:
                _logger.LogError(ex, "Unexpected Maxio boundary failure.");
                return new SubscriptionGatewayException("The billing provider request failed.", SubscriptionFailureKind.Unknown, null, ex);
        }
    }

    // --- Keys and helpers --------------------------------------------------------

    private static CancellationTokenSource LinkedBudget(CancellationToken callerToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private static string CustomerReference(string userKey) => $"eshop:{userKey}";

    private static string SubscriptionReference(string userKey, string planHandle) =>
        $"eshop:{userKey}:{planHandle}";

    private static string CustomerClaimKey(string userKey) => "customer:" + userKey;

    private static string SubscriptionClaimKey(string userKey, string planHandle) =>
        "subscription:" + userKey + ":" + planHandle;

    private static decimal ToPrice(long? cents) => cents.HasValue ? cents.Value / 100m : 0m;
}
