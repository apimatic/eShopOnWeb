using System;
using System.Collections.Generic;
using System.Linq;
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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Settle _settle;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, Settle settle, MaxioSettings settings,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settle = settle;
        _settings = settings;
        _logger = logger;
    }

    // ---- budgets: a read follows the caller's abort token; a write runs on the budget alone ----
    private CancellationTokenSource ReadBudget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        return cts;
    }

    private CancellationTokenSource WriteBudget() => new(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));

    // ---- plans ----
    public async Task<PlanListResult> ListPlansAsync(CancellationToken ct)
    {
        using var cts = ReadBudget(ct);
        var (all, truncated) = await Guard(() => FetchFamilyProducts(cts.Token));
        var plans = all.Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(ToPlan).ToList();
        return new PlanListResult { Plans = plans, Truncated = truncated };
    }

    // All products of the configured family, archived included (archived ones identify the family of old subscriptions).
    private async Task<(List<Product> Products, bool Truncated)> FetchFamilyProducts(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                    IncludeArchived = true,
                }, cancellationToken: ct);
            result.AddRange(items.Select(i => i.Product));
            if (items.Count < PageSize) return (result, false);
        }
        _logger.LogWarning("Maxio plan listing hit the {MaxPages}-page ceiling; result is truncated", MaxPages);
        return (result, true);
    }

    private async Task<HashSet<string>> RequireOfferedPlan(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");
        var (all, _) = await FetchFamilyProducts(ct);
        var offered = all.Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => p.Handle!).ToHashSet(StringComparer.Ordinal);
        if (!offered.Contains(planHandle))
            throw new SubscriptionException(400, "Unknown subscription plan.");
        return all.Where(p => !string.IsNullOrEmpty(p.Handle)).Select(p => p.Handle!).ToHashSet(StringComparer.Ordinal);
    }

    // ---- subscribe ----
    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        using var cts = WriteBudget();
        var token = cts.Token;
        var userRef = UserRef(userName);
        var key = HashKey(userRef);
        var familyHandles = await Guard(() => RequireOfferedPlan(planHandle, token));

        var customerId = await Guard(() => EnsureCustomer(userName, userRef, token));

        var sub = await Guard(() => _settle.Once($"sub:{key}:{planHandle}",
            async c => (await ListSubscriptions(customerId, c))
                .Where(s => IsLive(s) && InFamily(s, familyHandles) && s.Product?.Handle == planHandle)
                .OrderByDescending(s => s.Id).FirstOrDefault(),
            async (once, c) =>
            {
                try
                {
                    var resp = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = ParseCollectionMethod(_settings.PaymentCollectionMethod),
                            },
                        },
                    }, once, c);
                    return resp.Subscription ?? throw new SubscriptionException(502, "Billing system returned no subscription.");
                }
                catch (ApiException<CreateSubscriptionError> ex)
                {
                    ex.Error.Match(
                        onErrorListResponseModel: e => _logger.LogWarning("Maxio refused subscribe ({Status}): {Errors}", (int)ex.StatusCode, string.Join("; ", e.Errors)),
                        otherwise: raw => _logger.LogWarning("Maxio refused subscribe ({Status})", (int)raw.StatusCode));
                    throw;
                }
            }, token));

        _logger.LogInformation("Subscribe {Plan} for {User}: subscription {Id} state {State}", planHandle, key, sub.Id, sub.State);
        return ToDto(sub);
    }

    // Parent record: the Maxio customer that stands for the user (one per user, ever), keyed by reference.
    private async Task<int> EnsureCustomer(string userName, string userRef, CancellationToken ct)
    {
        var customer = await _settle.Once($"cust:{userRef}",
            c => FindCustomer(userRef, c),
            async (once, c) =>
            {
                var local = userName.Contains('@') ? userName.Split('@')[0] : userName;
                try
                {
                    return (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = local,
                                LastName = "eShop",
                                Email = userName.Contains('@') ? userName : userName + "@eshop.invalid",
                                Reference = userRef,
                            },
                        },
                    }, once, c)).Customer;
                }
                catch (ApiException<CreateCustomerError> ex)
                {
                    _logger.LogWarning("Maxio refused customer create ({Status})", (int)ex.StatusCode);
                    throw;
                }
            }, ct);
        return customer.Id ?? throw new SubscriptionException(502, "Billing system returned a customer without an id.");
    }

    private async Task<Customer?> FindCustomer(string userRef, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userRef }, cancellationToken: ct)).Customer;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int?> FindCustomerId(string userRef, CancellationToken ct) => (await FindCustomer(userRef, ct))?.Id;

    private async Task<List<Subscription>> ListSubscriptions(int customerId, CancellationToken ct) =>
        (await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct))
        .Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();

    // ---- my subscriptions ----
    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct)
    {
        using var cts = ReadBudget(ct);
        return await Guard(async () =>
        {
            var customerId = await FindCustomerId(UserRef(userName), cts.Token);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var (products, _) = await FetchFamilyProducts(cts.Token);
            var family = products.Where(p => !string.IsNullOrEmpty(p.Handle)).Select(p => p.Handle!).ToHashSet();
            return (IReadOnlyList<SubscriptionDto>)(await ListSubscriptions(customerId.Value, cts.Token))
                .Where(s => InFamily(s, family)).Select(ToDto).ToList();
        });
    }

    // ---- switch ----
    public async Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct)
    {
        using var cts = WriteBudget();
        var token = cts.Token;
        var userRef = UserRef(userName);
        var key = HashKey(userRef);
        var family = await Guard(() => RequireOfferedPlan(planHandle, token));
        var customerId = await Guard(() => RequireCustomerId(userRef, token));
        var owned = await Guard(() => RequireOwned(customerId, subscriptionId, family, token));
        if (!IsLive(owned)) throw new SubscriptionException(409, "The subscription is not active.");

        var sub = await Guard(() => _settle.Once($"switch:{key}:{subscriptionId}",
            async c => (await ListSubscriptions(customerId, c))
                .FirstOrDefault(s => s.Id == subscriptionId && IsLive(s) && s.Product?.Handle == planHandle),
            async (once, c) =>
            {
                try
                {
                    var resp = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, once, c);
                    return resp.Subscription ?? throw new SubscriptionException(502, "Billing system returned no subscription.");
                }
                catch (ApiException<MigrateSubscriptionProductError> ex)
                {
                    ex.Error.Match(
                        onErrorListResponseModel: e => _logger.LogWarning("Maxio refused switch ({Status}): {Errors}", (int)ex.StatusCode, string.Join("; ", e.Errors)),
                        otherwise: raw => _logger.LogWarning("Maxio refused switch ({Status})", (int)raw.StatusCode));
                    throw;
                }
            }, token));
        _logger.LogInformation("Switch subscription {Id} to {Plan} for {User}", subscriptionId, planHandle, key);
        return ToDto(sub);
    }

    // ---- cancel ----
    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        using var cts = WriteBudget();
        var token = cts.Token;
        var userRef = UserRef(userName);
        var key = HashKey(userRef);
        var customerId = await Guard(() => RequireCustomerId(userRef, token));
        var (products, _) = await Guard(() => FetchFamilyProducts(token));
        var family = products.Where(p => !string.IsNullOrEmpty(p.Handle)).Select(p => p.Handle!).ToHashSet();
        await Guard(() => RequireOwned(customerId, subscriptionId, family, token));

        var sub = await Guard(() => _settle.Once($"cancel:{key}:{subscriptionId}",
            async c => (await ListSubscriptions(customerId, c))
                .FirstOrDefault(s => s.Id == subscriptionId && !IsLive(s)),
            async (once, c) =>
            {
                var resp = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, once, c);
                return resp.Subscription ?? throw new SubscriptionException(502, "Billing system returned no subscription.");
            }, token));
        _logger.LogInformation("Cancel subscription {Id} for {User}: state {State}", subscriptionId, key, sub.State);
        return ToDto(sub);
    }

    // ---- helpers ----
    public static CollectionMethod? ParseCollectionMethod(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "remittance" => CollectionMethod.Remittance,
        "invoice" => CollectionMethod.Invoice,
        "automatic" => CollectionMethod.Automatic,
        "prepaid" => CollectionMethod.Prepaid,
        _ => null,
    };

    private async Task<int> RequireCustomerId(string userRef, CancellationToken ct) =>
        await FindCustomerId(userRef, ct) ?? throw new SubscriptionException(404, "Subscription not found.");

    // Ownership: the id must be one the caller's own customer holds, in the configured family; same 404 either way.
    private async Task<Subscription> RequireOwned(int customerId, int subscriptionId, HashSet<string> family, CancellationToken ct) =>
        (await ListSubscriptions(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId && InFamily(s, family))
        ?? throw new SubscriptionException(404, "Subscription not found.");

    private static string UserRef(string userName) => "eshop-user:" + userName.Trim().ToLowerInvariant();

    // Short, non-reversible tag for logs and lock keys (no e-mail in logs).
    private static string HashKey(string userRef) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(userRef)))[..12];

    private static bool IsLive(Subscription s) =>
        s.State is null || !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired
                             || s.State == SubscriptionState.FailedToCreate);

    private bool InFamily(Subscription s, HashSet<string> familyHandles)
    {
        var pf = s.Product?.ProductFamily?.Handle;
        if (pf is not null) return pf == _settings.ProductFamilyHandle;
        return s.Product?.Handle is { } h && familyHandles.Contains(h);
    }

    private static SubscriptionPlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name ?? p.Handle!,
        PriceInCents = p.PriceInCents ?? 0,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? "",
        PlanName = s.Product?.Name ?? "",
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0) / 100m,
        State = s.State?.Value ?? "",
        IsActive = IsLive(s),
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
    };

    // One ladder: SDK failures -> caller-safe SubscriptionException (never SDK text on the wire).
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (SubscriptionException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response ({Status})", (int)ex.StatusCode);
            throw new SubscriptionException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning("Maxio call failed: {Method} status {Status}", ex.Method, status);
            throw status switch
            {
                401 or 403 => new SubscriptionException(502, "Billing system unavailable.", ex),
                429 => new SubscriptionException(503, "Billing system temporarily unavailable.", ex),
                404 => new SubscriptionException(404, "Not found.", ex),
                409 or 422 => new SubscriptionException(422, "The billing system rejected the request.", ex),
                >= 400 and < 500 => new SubscriptionException(400, "The billing system rejected the request.", ex),
                _ => new SubscriptionException(502, "Billing system error.", ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(503, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(503, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new SubscriptionException(502, "Billing system unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            // budget exceeded or caller hung up on a read
            throw new SubscriptionException(503, "The request timed out.", ex);
        }
    }
}
