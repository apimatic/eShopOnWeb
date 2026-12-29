using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<IReadOnlyList<PlanDto>> GetPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string planHandle);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(ClaimsPrincipal user, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int subscriptionId, string planHandle);
    Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int subscriptionId);
}

/// <summary>
/// Maxio is the system of record: the customer's Maxio <c>reference</c> is the eShop user id, and
/// ownership of a subscription is its customer's reference. Nothing is stored locally.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int MaxPlanPages = 50;
    private const int PlanPageSize = 200;
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(30);
    // Maxio allows at most 4 concurrent calls per site.
    private static readonly SemaphoreSlim Gate = new(4, 4);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _log;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, Converge converge,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> log)
    {
        _client = client; _settings = settings; _converge = converge; _users = users; _log = log;
    }

    // ---------- public operations ----------

    public Task<IReadOnlyList<PlanDto>> GetPlansAsync(CancellationToken ct) =>
        Boundary(async () => (IReadOnlyList<PlanDto>)(await ReadOfferedPlans(ct)).Select(ToPlanDto).ToList(), ct);

    public Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string planHandle) =>
        Boundary(async () =>
        {
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;
            var caller = await ResolveCaller(user);
            await RequireOffered(planHandle, ct);

            var customer = await EnsureCustomer(caller, ct);
            var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing provider returned a customer without an id.");

            var sub = await _converge.Once($"sub:{caller.Id}:{planHandle}",
                c => FindLiveSubscription(customerId, planHandle, c),
                async c => (await Gated(() => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerReference = caller.Id,
                            // plans need no payment method: bill by invoice instead of card capture
                            PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                        }
                    }
                }, NoRetry, c), c)).Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription."),
                ct);
            _log.LogInformation("Subscribe ok: user {UserId} customer {CustomerId} subscription {SubscriptionId} plan {Plan}", caller.Id, customerId, sub.Id, planHandle);
            return ToDto(sub);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(ClaimsPrincipal user, CancellationToken ct) =>
        Boundary(async () =>
        {
            var caller = await ResolveCaller(user);
            var customer = await FindCustomer(caller.Id, ct);
            if (customer?.Id is not int id) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await Gated(() => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = id }, null, ct), ct);
            return subs.Select(s => s.Subscription).Where(s => s?.Id is not null).Select(s => ToDto(s!)).ToList();
        }, ct);

    public Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int subscriptionId, string planHandle) =>
        Boundary(async () =>
        {
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;
            var caller = await ResolveCaller(user);
            await RequireOffered(planHandle, ct);
            var current = await RequireOwned(caller, subscriptionId, ct);
            if (!IsLive(current))
                throw new SubscriptionException(409, "The subscription is not active and cannot be switched.");

            var result = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
                async c => { var s = await ReadSub(subscriptionId, c); return s.Product?.Handle == planHandle ? s : null; },
                async c => (await Gated(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                    }
                }, NoRetry, c), c)).Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription."),
                ct);
            _log.LogInformation("Switch ok: user {UserId} subscription {SubscriptionId} plan {Plan}", caller.Id, subscriptionId, planHandle);
            return ToDto(result);
        });

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int subscriptionId) =>
        Boundary(async () =>
        {
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;
            var caller = await ResolveCaller(user);
            await RequireOwned(caller, subscriptionId, ct);

            var result = await _converge.Once($"cancel:{subscriptionId}",
                async c => { var s = await ReadSub(subscriptionId, c); return IsCanceled(s) ? s : null; },
                async c => (await Gated(() => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId
                }, NoRetry, c), c)).Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription."),
                ct);
            _log.LogInformation("Cancel ok: user {UserId} subscription {SubscriptionId}", caller.Id, subscriptionId);
            return ToDto(result);
        });

    // ---------- helpers ----------

    private sealed record Caller(string Id, string Email, string UserName);

    private async Task<Caller> ResolveCaller(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        var u = string.IsNullOrWhiteSpace(name) ? null : await _users.FindByNameAsync(name);
        if (u is null) throw new SubscriptionException(401, "Unknown user.");
        return new Caller(u.Id, string.IsNullOrWhiteSpace(u.Email) ? u.UserName ?? name! : u.Email, u.UserName ?? name!);
    }

    private async Task<List<Product>> ReadOfferedPlans(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await Gated(() => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PlanPageSize,
            }, null, ct), ct);
            plans.AddRange(batch.Select(b => b.Product).Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null));
            if (batch.Count < PlanPageSize) return plans;
        }
        // never validate against, or return, a silently truncated plan set
        throw new SubscriptionException(502, "Plan catalog is too large to read completely.");
    }

    private async Task RequireOffered(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var plans = await ReadOfferedPlans(ct);
        if (!plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            throw new SubscriptionException(400, $"'{planHandle}' is not an available plan.");
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Gated(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, null, ct), ct);
            return r.Customer.Reference == reference ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomer(Caller caller, CancellationToken ct) =>
        _converge.Once($"cust:{caller.Id}",
            c => FindCustomer(caller.Id, c),
            async c =>
            {
                var local = caller.Email.Split('@')[0];
                var created = await Gated(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = caller.Email,
                            Reference = caller.Id,
                        }
                    }
                }, NoRetry, c), c);
                return created.Customer;
            }, ct);

    private async Task<Subscription?> FindLiveSubscription(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await Gated(() => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, null, ct), ct);
        return subs.Select(s => s.Subscription)
            .FirstOrDefault(s => s is not null && s.Product?.Handle == planHandle && IsLive(s));
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await Gated(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, null, ct), ct);
        return r.Subscription ?? throw new SubscriptionException(404, "Subscription not found.");
    }

    private async Task<Subscription> RequireOwned(Caller caller, int subscriptionId, CancellationToken ct)
    {
        Subscription s;
        try { s = await ReadSub(subscriptionId, ct); }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        { throw new SubscriptionException(404, "Subscription not found."); }
        if (s.Customer?.Reference != caller.Id)
            throw new SubscriptionException(404, "Subscription not found.");   // never reveal existence
        return s;
    }

    private static bool IsCanceled(Subscription s) => s.State?.Value == "canceled";
    private static bool IsLive(Subscription s) => s.State?.Value is not ("canceled" or "expired" or "failed_to_create");

    private static PlanDto ToPlanDto(Product p) =>
        new(p.Handle!, p.Name, p.PriceInCents, p.PriceInCents / 100m, p.Interval, p.IntervalUnit?.Value);

    private static SubscriptionDto ToDto(Subscription s) =>
        new(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.Product?.PriceInCents, s.Product?.PriceInCents / 100m,
            s.State?.Value, s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CanceledAt);

    private static async Task<T> Gated<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try { return await call(); }
        finally { Gate.Release(); }
    }

    /// <summary>One place where SDK failures become caller-safe failures.</summary>
    private async Task<T> Boundary<T>(Func<Task<T>> body, CancellationToken ct = default)
    {
        try
        {
            return await body();
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var l))
        { throw Provider(ex, string.Join("; ", l.Errors)); }
        catch (ApiException<MigrateSubscriptionProductError> ex) when (ex.Error.TryGetErrorListResponseModel(out var l))
        { throw Provider(ex, string.Join("; ", l.Errors)); }
        catch (ApiException ex) { throw Provider(ex, null); }
        catch (SdkTimeoutException ex)
        {
            _log.LogWarning(ex, "Billing provider timed out");
            throw new SubscriptionException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogWarning(ex, "Billing provider unreachable");
            throw new SubscriptionException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Billing provider credentials missing or rejected");
            throw new SubscriptionException(502, "The billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing operation exceeded its time budget.");
        }
    }

    private SubscriptionException Provider(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        _log.LogWarning("Billing provider answered {Status} for {Method} {Path}: {Detail}", status, ex.Method, ex.RequestUri?.AbsolutePath, detail);
        if (ex is ResponseDeserializationException && status < 400)
            return new SubscriptionException(502, "The billing provider returned a response that could not be processed.", ex);
        return status switch
        {
            401 or 403 => new SubscriptionException(502, "The billing provider is unavailable.", ex),
            429 => new SubscriptionException(503, "The billing provider is busy; try again shortly.", ex),
            404 => new SubscriptionException(404, "Not found.", ex),
            422 => new SubscriptionException(422, string.IsNullOrWhiteSpace(detail) ? "The billing provider rejected the request." : detail, ex),
            >= 400 and < 500 => new SubscriptionException(422, "The billing provider rejected the request.", ex),
            _ => new SubscriptionException(502, "The billing provider failed to process the request.", ex),
        };
    }
}
