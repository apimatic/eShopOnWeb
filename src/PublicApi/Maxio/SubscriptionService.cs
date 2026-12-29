using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private const string CatalogCacheKey = "maxio:plan-catalog";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly KeyedGate _gate;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, IMemoryCache cache,
        KeyedGate gate, UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _cache = cache;
        _gate = gate;
        _users = users;
        _logger = logger;
    }

    // The ONE place the Maxio customer reference is built from a user.
    internal static string CustomerReference(string userName) => "eshop-user:" + userName.Trim().ToLowerInvariant();

    // ---------- plans ----------

    public async Task<PlanListDto> ListPlansAsync(CancellationToken ct)
    {
        using var budget = Budget(ct, linkCaller: true);
        return await Guard(() => GetCatalogAsync(budget.Token));
    }

    private async Task<PlanListDto> GetCatalogAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(CatalogCacheKey, out PlanListDto? cached) && cached is not null)
            return cached;

        var plans = new List<PlanDto>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new PlanDto(p.Handle, p.Name ?? p.Handle, p.Description,
                    (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.ToString()));
            }

            if (items.Count < PageSize) { truncated = false; break; }
        }

        var result = new PlanListDto(plans, truncated);
        if (!truncated) _cache.Set(CatalogCacheKey, result, _settings.PlanCacheDuration);
        return result;
    }

    private async Task<PlanDto> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var catalog = await GetCatalogAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (catalog.Truncated)
            throw new SubscriptionException(503, "The plan catalog is temporarily unavailable.");
        throw new SubscriptionException(400, $"Unknown plan '{handle}'.");
    }

    // ---------- subscribe ----------

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        // Write: runs on the call budget only, so a hang-up never cuts a write Maxio may already be carrying out.
        using var budget = Budget(ct, linkCaller: false);
        var token = budget.Token;
        return await Guard(async () =>
        {
            var plan = await RequirePlanAsync(planHandle, token);
            var reference = CustomerReference(userName);
            return await _gate.RunAsync($"subscribe|{reference}|{plan.Handle}", async () =>
            {
                var customerId = await EnsureCustomerAsync(userName, reference, token);

                var existing = await FindHeldSubscriptionAsync(customerId, plan.Handle, token);
                if (existing is not null)
                {
                    _logger.LogInformation("Subscribe: found-existing subscription {SubscriptionId} for {Reference} on {Plan}", existing.Id, reference, plan.Handle);
                    return new SubscribeResult(ToDto(existing), false);
                }

                try
                {
                    var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerReference = reference,
                                // Plans need no payment method: bill by invoice (remittance) instead of card-on-file automatic collection.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            }
                        }
                    }, cancellationToken: token);
                    var sub = created.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                    _logger.LogInformation("Subscribe: created subscription {SubscriptionId} for {Reference} on {Plan}", sub.Id, reference, plan.Handle);
                    return new SubscribeResult(ToDto(sub), true);
                }
                catch (Exception ex) when (ex is SdkException)
                {
                    _logger.LogWarning(ex, "Subscribe write failed for {Reference}/{Plan}; re-reading Maxio", reference, plan.Handle);
                    var landed = await FindHeldSubscriptionAsync(customerId, plan.Handle, token);
                    if (landed is not null) return new SubscribeResult(ToDto(landed), false);
                    throw;
                }
            }, token);
        });
    }

    private async Task<int> EnsureCustomerAsync(string userName, string reference, CancellationToken ct)
    {
        var found = await FindCustomerAsync(reference, ct);
        if (found is not null) return found.Value;

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email ?? userName;
        var local = email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                        LastName = "Customer",
                        Email = email,
                        Reference = reference,
                    }
                }
            }, cancellationToken: ct);
            var id = created.Customer.Id;
            if (id is null) throw new SubscriptionException(502, "Billing returned no customer id.");
            return id.Value;
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Customer create failed for {Reference}; re-reading Maxio", reference);
            var landed = await FindCustomerAsync(reference, ct);
            if (landed is not null) return landed.Value;
            throw;
        }
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var c = response.Customer;
            // match carries the key we sent
            return string.Equals(c.Reference, reference, StringComparison.Ordinal) ? c.Id : null;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // a real 404 is absence; anything else is a failure
        }
    }

    private static bool IsHeld(Subscription s) =>
        s.State is not null && !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired
                                 || s.State == SubscriptionState.FailedToCreate);

    private async Task<Subscription?> FindHeldSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription)
            .FirstOrDefault(s => s is not null && IsHeld(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal));
    }

    // ---------- my subscriptions ----------

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct)
    {
        using var budget = Budget(ct, linkCaller: true);
        var token = budget.Token;
        return await Guard<IReadOnlyList<SubscriptionDto>>(async () =>
        {
            var customerId = await FindCustomerAsync(CustomerReference(userName), token);
            if (customerId is null) return Array.Empty<SubscriptionDto>();

            var catalog = await GetCatalogAsync(token);
            var handles = catalog.Plans.Select(p => p.Handle).ToHashSet(StringComparer.Ordinal);
            var list = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: token);
            return list.Select(r => r.Subscription)
                .Where(s => s?.Id is not null && s.Product?.Handle is not null && handles.Contains(s.Product.Handle))
                .Select(s => ToDto(s!))
                .ToList();
        });
    }

    // ---------- switch ----------

    public async Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string newPlanHandle, CancellationToken ct)
    {
        using var budget = Budget(ct, linkCaller: false);
        var token = budget.Token;
        return await Guard(async () =>
        {
            var plan = await RequirePlanAsync(newPlanHandle, token);
            return await _gate.RunAsync($"sub|{subscriptionId}", async () =>
            {
                var current = await ReadOwnedAsync(userName, subscriptionId, token);
                if (string.Equals(current.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                    return ToDto(current); // already there: the success for every caller
                if (current.State == SubscriptionState.Canceled || current.State == SubscriptionState.Expired)
                    throw new SubscriptionException(409, "The subscription is not active.");

                try
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, cancellationToken: token);
                    var sub = migrated.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                    _logger.LogInformation("Switch: subscription {SubscriptionId} moved to {Plan}", subscriptionId, plan.Handle);
                    return ToDto(sub);
                }
                catch (SdkException ex)
                {
                    _logger.LogWarning(ex, "Switch write failed for subscription {SubscriptionId}; re-reading Maxio", subscriptionId);
                    var after = await ReadOwnedAsync(userName, subscriptionId, token);
                    if (string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal)) return ToDto(after);
                    throw;
                }
            }, token);
        });
    }

    // ---------- cancel ----------

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        using var budget = Budget(ct, linkCaller: false);
        var token = budget.Token;
        return await Guard(async () =>
            await _gate.RunAsync($"sub|{subscriptionId}", async () =>
            {
                var current = await ReadOwnedAsync(userName, subscriptionId, token);
                if (current.State == SubscriptionState.Canceled) return ToDto(current);

                try
                {
                    var canceled = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: token);
                    var sub = canceled.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                    _logger.LogInformation("Cancel: subscription {SubscriptionId} now {State}", subscriptionId, sub.State);
                    return ToDto(sub);
                }
                catch (SdkException ex)
                {
                    _logger.LogWarning(ex, "Cancel write failed for subscription {SubscriptionId}; re-reading Maxio", subscriptionId);
                    var after = await ReadOwnedAsync(userName, subscriptionId, token);
                    if (after.State == SubscriptionState.Canceled) return ToDto(after);
                    throw;
                }
            }, token));
    }

    // ---------- helpers ----------

    private async Task<Subscription> ReadOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            sub = null;
        }
        // Another user's subscription is indistinguishable from a missing one.
        if (sub is null || !string.Equals(sub.Customer?.Reference, CustomerReference(userName), StringComparison.Ordinal))
            throw new SubscriptionException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0,
        s.State?.ToString() ?? "unknown",
        s.Product?.Handle ?? "",
        s.Product?.Name ?? s.Product?.Handle ?? "",
        (s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0) / 100m,
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CanceledAt);

    private CancellationTokenSource Budget(CancellationToken caller, bool linkCaller)
    {
        var cts = linkCaller ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
        cts.CancelAfter(_settings.CallBudget);
        return cts;
    }

    private static string RejectionDetail(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> a
                when a.Error.TryGetErrorListResponseModel(out var m1):
                errors = m1.Errors; break;
            case MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> b
                when b.Error.TryGetErrorListResponseModel(out var m2):
                errors = m2.Errors; break;
        }
        return errors is { Count: > 0 } ? " " + string.Join("; ", errors) : "";
    }

    /// <summary>One ladder translating every SDK failure into a caller-safe SubscriptionException.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException ex) // typed, raw, and ResponseDeserializationException all carry StatusCode
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning(ex, "Maxio answered {Status}{Detail}", status, RejectionDetail(ex));
            if (ex is ResponseDeserializationException && status is >= 200 and < 300)
                throw new SubscriptionException(502, "Billing returned a response that could not be processed.", ex);
            throw status switch
            {
                401 or 403 => new SubscriptionException(502, "Billing is unavailable.", ex),
                429 => new SubscriptionException(503, "Billing is temporarily unavailable.", ex),
                404 => new SubscriptionException(404, "Not found.", ex),
                422 or 400 => new SubscriptionException(422, "Billing rejected the request." + RejectionDetail(ex), ex),
                _ => new SubscriptionException(502, "Billing failed to process the request.", ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new SubscriptionException(504, "Billing did not answer in time; the outcome is unknown, retry to settle it.", ex);
        }
        catch (SdkException ex) // connection, auth scheme
        {
            _logger.LogError(ex, "Maxio call failed");
            throw new SubscriptionException(502, "Billing is unavailable.", ex);
        }
    }
}
