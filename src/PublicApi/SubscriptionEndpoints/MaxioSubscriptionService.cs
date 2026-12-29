using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using CustomerRequests = MaxioAdvancedBilling.Requests.Customers;
using FamilyRequests = MaxioAdvancedBilling.Requests.ProductFamilies;
using Mx = MaxioAdvancedBilling.Models;
using ProductRequests = MaxioAdvancedBilling.Requests.SubscriptionProducts;
using StatusRequests = MaxioAdvancedBilling.Requests.SubscriptionStatus;
using SubscriptionRequests = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscription billing on top of Maxio Advanced Billing (system of record).
/// The eShop user id is the Maxio customer reference; no subscription state is stored locally.
/// </summary>
public class MaxioSubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(10);

    /// <summary>Every write passes this so the SDK never resends it.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    // Fixed set of locks picked by the user id's hash: nothing is kept per user.
    private static readonly SemaphoreSlim[] Locks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> users, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<(List<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken requestAborted)
    {
        using var cts = Linked(requestAborted);
        return await Guard(() => ReadPlans(cts.Token));
    }

    private async Task<(List<PlanDto> Plans, bool Truncated)> ReadPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new FamilyRequests.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item?.Product;
                if (p is null || string.IsNullOrWhiteSpace(p.Handle) || p.ArchivedAt is not null) continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents is long c ? c / 100m : null,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (items.Count < PerPage) return (plans, false);
        }
        return (plans, true);
    }

    private async Task RequirePlanOffered(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionFailure(422, "planHandle is required.");
        var (plans, truncated) = await ReadPlans(ct);
        if (plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) return;
        if (truncated)
            throw new SubscriptionFailure(502, "The plan list could not be read completely; try again later.");
        throw new SubscriptionFailure(422, $"'{handle}' is not an available plan.");
    }

    // -------------------------------------------------------------- reads

    public async Task<List<SubscriptionDto>> ListMineAsync(string userName, CancellationToken requestAborted)
    {
        using var cts = Linked(requestAborted);
        return await Guard(async () =>
        {
            var user = await ResolveUser(userName);
            var customerId = await FindCustomerId(user.Id, cts.Token);
            if (customerId is null) return new List<SubscriptionDto>();
            var subs = await ListSubscriptions(customerId.Value, cts.Token);
            return subs.Select(ToDto).ToList();
        });
    }

    // ---------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken requestAborted) =>
        Guard(async () =>
        {
            var user = await ResolveUser(userName);
            using var budget = new CancellationTokenSource(Budget);
            using var read = Linked(requestAborted);

            await RequirePlanOffered(planHandle, read.Token);
            var handle = planHandle!;

            return await Turn(user.Id, async () =>
            {
                var customerId = await EnsureCustomer(user, budget.Token);

                Mx.Subscription? Match(IEnumerable<Mx.SubscriptionResponse> subs) => subs
                    .Select(s => s.Subscription)
                    .FirstOrDefault(s => s is not null && IsLive(s) &&
                                         string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal));

                var existing = Match(await ListSubscriptions(customerId, read.Token));
                if (existing is not null)
                {
                    _logger.LogInformation("Subscribe: user {UserId} already holds live subscription {SubscriptionId} on {Plan}", user.Id, existing.Id, handle);
                    return ToDto(existing);
                }

                var dto = await Write("subscribe",
                    async () => (await _client.Subscriptions.CreateSubscription(
                        new SubscriptionRequests.CreateSubscriptionOperationRequest
                        {
                            Body = new Mx.CreateSubscriptionRequest
                            {
                                Subscription = new Mx.CreateSubscription
                                {
                                    ProductHandle = handle,
                                    CustomerId = customerId,
                                    // No card is captured: the shopper is invoiced and pays by remittance.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        }, requestOptions: SendOnce, cancellationToken: budget.Token)).Subscription,
                    async ct => Match(await ListSubscriptions(customerId, ct)));
                _logger.LogInformation("Subscribed user {UserId} to {Plan}: subscription {SubscriptionId} state {State}", user.Id, handle, dto.Id, dto.State);
                if (!dto.IsActive)
                    _logger.LogWarning("Subscription {SubscriptionId} was created in state {State}", dto.Id, dto.State);
                return dto;
            }, budget.Token);
        });

    // ------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken requestAborted) =>
        Guard(async () =>
        {
            var user = await ResolveUser(userName);
            using var budget = new CancellationTokenSource(Budget);
            using var read = Linked(requestAborted);

            await RequirePlanOffered(planHandle, read.Token);
            var target = planHandle!;

            return await Turn(user.Id, async () =>
            {
                var (customerId, sub) = await FindOwned(user.Id, subscriptionId, read.Token);

                bool OnTarget(Mx.Subscription s) => IsLive(s) && string.Equals(s.Product?.Handle, target, StringComparison.Ordinal);
                if (OnTarget(sub)) return ToDto(sub);
                if (!IsLive(sub))
                    throw new SubscriptionFailure(409, "The subscription is no longer active and cannot be switched.");

                var dto = await Write("switch",
                    async () => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new ProductRequests.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new Mx.SubscriptionProductMigrationRequest
                            {
                                Migration = new Mx.SubscriptionProductMigration
                                {
                                    ProductHandle = target,
                                },
                            },
                        }, requestOptions: SendOnce, cancellationToken: budget.Token)).Subscription,
                    async ct =>
                    {
                        var s = (await ListSubscriptions(customerId, ct)).Select(r => r.Subscription)
                            .FirstOrDefault(x => x?.Id == subscriptionId);
                        return s is not null && OnTarget(s) ? s : null;
                    });
                _logger.LogInformation("Switched subscription {SubscriptionId} of user {UserId} to {Plan}", subscriptionId, user.Id, target);
                return dto;
            }, budget.Token);
        });

    // ------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken requestAborted) =>
        Guard(async () =>
        {
            var user = await ResolveUser(userName);
            using var budget = new CancellationTokenSource(Budget);
            using var read = Linked(requestAborted);

            return await Turn(user.Id, async () =>
            {
                var (customerId, sub) = await FindOwned(user.Id, subscriptionId, read.Token);
                if (sub.State == SubscriptionState.Canceled) return ToDto(sub);

                var dto = await Write("cancel",
                    async () => (await _client.SubscriptionStatus.CancelSubscription(
                        new StatusRequests.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        requestOptions: SendOnce, cancellationToken: budget.Token)).Subscription,
                    async ct =>
                    {
                        var s = (await ListSubscriptions(customerId, ct)).Select(r => r.Subscription)
                            .FirstOrDefault(x => x?.Id == subscriptionId);
                        return s is not null && s.State == SubscriptionState.Canceled ? s : null;
                    });
                _logger.LogInformation("Canceled subscription {SubscriptionId} of user {UserId}", subscriptionId, user.Id);
                return dto;
            }, budget.Token);
        });

    // ------------------------------------------------------------ helpers

    private async Task<ApplicationUser> ResolveUser(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        if (user is null) throw new SubscriptionFailure(401, "Unknown user.");
        return user;
    }

    private static CancellationTokenSource Linked(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static bool IsLive(Mx.Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(Mx.SubscriptionResponse r) => ToDto(r.Subscription!);

    private static SubscriptionDto ToDto(Mx.Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        Price = s.ProductPriceInCents is long c ? c / 100m : null,
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
        IsActive = s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
    };

    private async Task<IReadOnlyList<Mx.SubscriptionResponse>> ListSubscriptions(int customerId, CancellationToken ct) =>
        (await _client.Customers.ListCustomerSubscriptions(
            new CustomerRequests.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct))
        .Where(r => r?.Subscription?.Id is not null).ToList();

    private async Task<int?> FindCustomerId(string userId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new CustomerRequests.ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            var c = r.Customer;
            return string.Equals(c.Reference, userId, StringComparison.Ordinal) ? c.Id : null;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken budget)
    {
        var found = await FindCustomerId(user.Id, budget);
        if (found is int id) return id;

        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionFailure(422, "The account has no e-mail address; one is required to subscribe.");

        var name = user.UserName ?? user.Email;
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CustomerRequests.CreateCustomerOperationRequest
                {
                    Body = new Mx.CreateCustomerRequest
                    {
                        Customer = new Mx.CreateCustomer
                        {
                            FirstName = name,
                            LastName = name,
                            Email = user.Email,
                            Reference = user.Id,
                        },
                    },
                }, requestOptions: SendOnce, cancellationToken: budget);
            if (created.Customer.Id is int newId) return newId;
            throw new SubscriptionFailure(502, "Billing returned an unreadable customer.");
        }
        catch (Exception ex) when (ex is not SubscriptionFailure && (IsUnknownOutcome(ex) || IsRefusal(ex)))
        {
            // Dropped call, or "reference already taken": the customer may exist now.
            using var cts = new CancellationTokenSource(ReconcileBudget);
            try
            {
                if (await FindCustomerId(user.Id, cts.Token) is int again) return again;
            }
            catch (Exception readEx) { _logger.LogError(readEx, "Customer reconcile read failed for user {UserId}", user.Id); }
            throw Translate(ex, "create customer", IsUnknownOutcome(ex));
        }
    }

    private async Task<(int CustomerId, Mx.Subscription Sub)> FindOwned(string userId, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerId(userId, ct);
        if (customerId is null) throw new SubscriptionFailure(404, "Subscription not found.");
        var sub = (await ListSubscriptions(customerId.Value, ct)).Select(r => r.Subscription!)
            .FirstOrDefault(s => s.Id == subscriptionId);
        if (sub is null) throw new SubscriptionFailure(404, "Subscription not found.");
        return (customerId.Value, sub);
    }

    /// <summary>Sends a write once; after a dropped call or a refusal, reads once more to see whether it took effect.</summary>
    private async Task<SubscriptionDto> Write(string what, Func<Task<Mx.Subscription?>> write,
        Func<CancellationToken, Task<Mx.Subscription?>> proof)
    {
        try
        {
            var s = await write();
            if (s is not null) return ToDto(s);
            throw new SubscriptionFailure(502, "Billing returned an empty answer; outcome unknown.");
        }
        catch (Exception ex) when (ex is not SubscriptionFailure && (IsUnknownOutcome(ex) || IsRefusal(ex)))
        {
            using var cts = new CancellationTokenSource(ReconcileBudget);
            try
            {
                var found = await proof(cts.Token);
                if (found is not null)
                {
                    _logger.LogWarning("{What}: write answered {Kind} but its effect is present; treated as success", what, ex.GetType().Name);
                    return ToDto(found);
                }
            }
            catch (Exception readEx) { _logger.LogError(readEx, "{What}: reconcile read failed", what); }
            throw Translate(ex, what, IsUnknownOutcome(ex));
        }
        catch (Exception ex) when (ex is not SubscriptionFailure)
        {
            throw Translate(ex, what, false);
        }
    }

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException or OperationCanceledException ||
        (ex is ResponseDeserializationException d && (int)d.StatusCode is >= 200 and < 300);

    // 422 refusals ("already exists", "already canceled", "unchanged") are settled by the read; other answers stand.
    private static bool IsRefusal(Exception ex) => ex is ApiException a && (int)a.StatusCode == 422;

    private async Task<T> Turn<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = Locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)Locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionFailure) { throw; }
        catch (Exception ex)
        {
            throw Translate(ex, "request", IsUnknownOutcome(ex));
        }
    }

    private SubscriptionFailure Translate(Exception ex, string what, bool outcomeUnknown)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = Detail(api);
                _logger.LogError("Maxio {What} failed with HTTP {Status}: {Detail}", what, status, detail);
                if (outcomeUnknown || status >= 500)
                    return new SubscriptionFailure(502, $"Billing is unavailable; the outcome of '{what}' is unknown.", ex);
                if (status == 422)
                    return new SubscriptionFailure(422, string.IsNullOrEmpty(detail) ? "Billing rejected the request." : detail, ex);
                if (status == 429)
                    return new SubscriptionFailure(503, "Billing is temporarily unavailable.", ex);
                return new SubscriptionFailure(502, "Billing is unavailable.", ex);
            case OperationCanceledException:
                _logger.LogError("Maxio {What} timed out (budget)", what);
                return new SubscriptionFailure(504, $"Billing timed out; the outcome of '{what}' is unknown.", ex);
            case SdkException sdk:
                _logger.LogError(sdk, "Maxio {What} failed", what);
                return new SubscriptionFailure(502, outcomeUnknown
                    ? $"Billing did not answer; the outcome of '{what}' is unknown."
                    : "Billing is unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure during {What}", what);
                return new SubscriptionFailure(500, "Unexpected error.", ex);
        }
    }

    private static string Detail(ApiException ex)
    {
        static string Cap(string s) => s.Length > 2048 ? s[..2048] : s;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e:
                return e.Error.TryGetErrorListResponseModel(out var l1) ? Cap(string.Join("; ", l1.Errors)) : Raw(e.Error);
            case ApiException<MigrateSubscriptionProductError> e:
                return e.Error.TryGetErrorListResponseModel(out var l2) ? Cap(string.Join("; ", l2.Errors)) : Raw(e.Error);
            case ApiException<RawError> e:
                return Cap(e.Error.ReadAsString());
            case ApiException<ListProductsForProductFamilyError> e:
                return e.Error.TryGetString(out var s) ? Cap(s) : Raw(e.Error);
            default:
                return "";
        }

        static string Raw(ApiError e) => e.TryGetRawError(out var raw) ? Cap(raw.ReadAsString()) : "";
    }
}
