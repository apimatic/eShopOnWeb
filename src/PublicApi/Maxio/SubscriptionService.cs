using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sdk = MaxioAdvancedBilling.Models;
using SdkEnums = MaxioAdvancedBilling.Models.Enums;
using SdkRequests = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<ListSubscriptionPlansResponse> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionResult> SubscribeAsync(Subscriber who, string? planHandle, CancellationToken ct);
    Task<ListSubscriptionsResponse> ListMineAsync(Subscriber who, CancellationToken ct);
    Task<SubscriptionResult> SwitchAsync(Subscriber who, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionResult> CancelAsync(Subscriber who, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// The single class that talks to Maxio Advanced Billing. Maxio is the system of record: nothing is
/// persisted locally; the shopper's Maxio customer is found by reference (= the JWT user name).
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(20);

    // Every write is sent exactly once: the SDK must never resend it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    // Fixed set of locks picked by hash of the shopper's reference; nothing is kept per user.
    private static readonly SemaphoreSlim[] Turns =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---- budgets: a read stops when the caller goes away; a write runs on the budget alone ----
    private sealed class Budget : IDisposable
    {
        private readonly CancellationTokenSource _read;
        private readonly CancellationTokenSource _write;
        public CancellationToken Read => _read.Token;
        public CancellationToken Write => _write.Token;

        public Budget(CancellationToken caller, TimeSpan total)
        {
            _read = CancellationTokenSource.CreateLinkedTokenSource(caller);
            _read.CancelAfter(total);
            _write = new CancellationTokenSource(total);
        }

        public void Dispose()
        {
            _read.Dispose();
            _write.Dispose();
        }
    }

    // ================= plans =================

    public async Task<ListSubscriptionPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        using var budget = new Budget(ct, DefaultBudget);
        return await GuardRead("list plans", () => LoadPlansAsync(budget.Read));
    }

    private async Task<ListSubscriptionPlansResponse> LoadPlansAsync(CancellationToken ct)
    {
        var result = new ListSubscriptionPlansResponse();
        var family = "handle:" + _settings.ProductFamilyHandle;
        for (var page = 1; ; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new SdkRequests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = family,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item?.Product;
                if (p is null || string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null)
                    continue;
                result.Plans.Add(new SubscriptionPlanDto
                {
                    Handle = p.Handle!,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (items.Count < PerPage)
                return result;
            if (page >= MaxPlanPages)
            {
                result.Truncated = true;
                _logger.LogWarning("Plan listing stopped at the {Pages}-page cap; result is truncated.", MaxPlanPages);
                return result;
            }
        }
    }

    /// <summary>The handle must be one the app offers; a truncated list cannot decide, so it refuses.</summary>
    private async Task EnsureOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "planHandle is required.");
        var plans = await GuardRead("list plans", () => LoadPlansAsync(ct));
        if (plans.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
            return;
        if (plans.Truncated)
            throw new SubscriptionException(503, "The plan list is temporarily incomplete; try again later.");
        throw new SubscriptionException(400, $"'{handle}' is not an available subscription plan.");
    }

    // ================= subscribe =================

    public async Task<SubscriptionResult> SubscribeAsync(Subscriber who, string? planHandle, CancellationToken ct)
    {
        using var budget = new Budget(ct, SubscribeBudget);
        await EnsureOfferedAsync(planHandle, budget.Read);

        return await TakeTurn(who.Reference, async () =>
        {
            var customerId = await EnsureCustomerAsync(who, budget);

            // Repeat: the caller already holds a live subscription to this plan.
            var existing = await FindLiveOnPlanAsync(customerId, planHandle!, budget.Read);
            if (existing is not null)
            {
                _logger.LogWarning("Subscribe repeat for {Reference} on {Plan} answered with subscription {Id}.",
                    who.Reference, planHandle, existing.Id);
                return new SubscriptionResult { Subscription = ToDto(existing), AlreadyApplied = true };
            }

            // Plans need no card: bill by invoice/remittance, whichever the site's architecture allows.
            var collection = await CollectionMethodAsync(budget.Read);

            var created = await Settle("create subscription",
                write: async wct =>
                {
                    try
                    {
                        var r = await _client.Subscriptions.CreateSubscription(
                            new SdkRequests.Subscriptions.CreateSubscriptionOperationRequest
                            {
                                Body = new Sdk.CreateSubscriptionRequest
                                {
                                    Subscription = new Sdk.CreateSubscription
                                    {
                                        ProductHandle = planHandle,
                                        CustomerId = customerId,
                                        PaymentCollectionMethod = collection,
                                    },
                                },
                            }, SendOnce, wct);
                        return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                    }
                    catch (ApiException<CreateSubscriptionError> e)
                    {
                        throw new Refusal(e.StatusCode, e.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null, e);
                    }
                },
                prove: rct => FindLiveOnPlanAsync(customerId, planHandle!, rct),
                proveOnRefusal: false, budget);

            _logger.LogInformation("Subscribed {Reference} to {Plan}: subscription {Id} state {State}.",
                who.Reference, planHandle, created.Id, created.State?.Value);
            return new SubscriptionResult { Subscription = ToDto(created) };
        }, budget.Read);
    }

    private static SdkEnums.CollectionMethod? _collectionMethod;

    /// <summary>Relationship Invoicing sites allow remittance; statement-based sites allow invoice.</summary>
    private async Task<SdkEnums.CollectionMethod?> CollectionMethodAsync(CancellationToken ct)
    {
        if (_collectionMethod is not null)
            return _collectionMethod;
        var site = await GuardRead("read site", () => _client.Sites.ReadSite(cancellationToken: ct));
        var enabled = site.Site.RelationshipInvoicingEnabled;
        var method = enabled is null ? null : enabled.Value ? SdkEnums.CollectionMethod.Remittance : SdkEnums.CollectionMethod.Invoice;
        if (method is not null)
            _collectionMethod = method; // site architecture does not change at runtime
        return method;
    }

    // ================= list mine =================

    public async Task<ListSubscriptionsResponse> ListMineAsync(Subscriber who, CancellationToken ct)
    {
        using var budget = new Budget(ct, DefaultBudget);
        var customerId = await FindCustomerIdAsync(who.Reference, budget.Read);
        var response = new ListSubscriptionsResponse();
        if (customerId is null)
            return response;
        var subs = await ListSubscriptionsOf(customerId.Value, budget.Read);
        response.Subscriptions.AddRange(subs.Select(ToDto));
        return response;
    }

    // ================= switch =================

    public async Task<SubscriptionResult> SwitchAsync(Subscriber who, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        using var budget = new Budget(ct, DefaultBudget);
        await EnsureOfferedAsync(planHandle, budget.Read);

        return await TakeTurn(who.Reference, async () =>
        {
            var owned = await RequireOwnedAsync(who, subscriptionId, budget.Read);

            if (HandleOf(owned) == planHandle && IsLive(owned))
                return new SubscriptionResult { Subscription = ToDto(owned), AlreadyApplied = true };
            if (!IsLive(owned))
                throw new SubscriptionException(409, "The subscription is not active and cannot be switched.");

            var moved = await Settle("switch plan",
                write: async wct =>
                {
                    try
                    {
                        var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new SdkRequests.SubscriptionProducts.MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = subscriptionId,
                                Body = new Sdk.SubscriptionProductMigrationRequest
                                {
                                    Migration = new Sdk.SubscriptionProductMigration { ProductHandle = planHandle },
                                },
                            }, SendOnce, wct);
                        return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                    }
                    catch (ApiException<MigrateSubscriptionProductError> e)
                    {
                        throw new Refusal(e.StatusCode, e.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null, e);
                    }
                },
                prove: async rct =>
                {
                    var s = (await _client.Subscriptions.ReadSubscription(
                        new SdkRequests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: rct)).Subscription;
                    return s is not null && HandleOf(s) == planHandle && IsLive(s) ? s : null;
                },
                proveOnRefusal: false, budget);

            _logger.LogInformation("Switched subscription {Id} of {Reference} to {Plan}.", subscriptionId, who.Reference, planHandle);
            return new SubscriptionResult { Subscription = ToDto(moved) };
        }, budget.Read);
    }

    // ================= cancel =================

    public async Task<SubscriptionResult> CancelAsync(Subscriber who, int subscriptionId, CancellationToken ct)
    {
        using var budget = new Budget(ct, DefaultBudget);

        return await TakeTurn(who.Reference, async () =>
        {
            var owned = await RequireOwnedAsync(who, subscriptionId, budget.Read);
            if (IsCanceled(owned))
                return new SubscriptionResult { Subscription = ToDto(owned), AlreadyApplied = true };

            var canceled = await Settle("cancel subscription",
                write: async wct =>
                {
                    try
                    {
                        var r = await _client.SubscriptionStatus.CancelSubscription(
                            new SdkRequests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                            SendOnce, wct);
                        return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                    }
                    catch (ApiException<CancelSubscriptionError> e)
                    {
                        throw new Refusal(e.StatusCode, "The billing provider refused the cancellation.", e);
                    }
                },
                prove: async rct =>
                {
                    var s = (await _client.Subscriptions.ReadSubscription(
                        new SdkRequests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: rct)).Subscription;
                    return s is not null && IsCanceled(s) ? s : null;
                },
                proveOnRefusal: true, budget);

            _logger.LogInformation("Canceled subscription {Id} of {Reference}.", subscriptionId, who.Reference);
            return new SubscriptionResult { Subscription = ToDto(canceled) };
        }, budget.Read);
    }

    // ================= customer =================

    private async Task<int> EnsureCustomerAsync(Subscriber who, Budget budget)
    {
        var found = await FindCustomerIdAsync(who.Reference, budget.Read);
        if (found is not null)
            return found.Value;

        var (first, last) = NameFrom(who);
        var customer = await Settle("create customer",
            write: async wct =>
            {
                try
                {
                    var r = await _client.Customers.CreateCustomer(
                        new SdkRequests.Customers.CreateCustomerOperationRequest
                        {
                            Body = new Sdk.CreateCustomerRequest
                            {
                                Customer = new Sdk.CreateCustomer
                                {
                                    FirstName = first,
                                    LastName = last,
                                    Email = who.Email,
                                    Reference = who.Reference,
                                },
                            },
                        }, SendOnce, wct);
                    return r.Customer;
                }
                catch (ApiException<CreateCustomerError> e)
                {
                    throw new Refusal(e.StatusCode, "The billing provider refused the customer.", e);
                }
            },
            prove: async rct =>
            {
                var id = await FindCustomerIdAsync(who.Reference, rct);
                return id is null ? null : new Sdk.Customer { Id = id };
            },
            proveOnRefusal: true, budget);

        return customer.Id ?? throw new SubscriptionException(502, "Billing provider returned a customer without an id.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await GuardRead("read customer", async () =>
            {
                try
                {
                    var r = await _client.Customers.ReadCustomerByReference(
                        new SdkRequests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                        cancellationToken: ct);
                    return r.Customer.Id;
                }
                catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
                {
                    return (int?)null; // a genuine "no such customer" - never a parse failure
                }
            });
        }
        catch (SubscriptionException) { throw; }
    }

    private static (string First, string Last) NameFrom(Subscriber who)
    {
        var local = who.Email.Split('@')[0];
        return (string.IsNullOrWhiteSpace(local) ? who.Reference : local, "Shopper");
    }

    // ================= subscriptions =================

    private Task<IReadOnlyList<Sdk.Subscription>> ListSubscriptionsOf(int customerId, CancellationToken ct) =>
        GuardRead("list subscriptions", async () =>
        {
            var list = await _client.Customers.ListCustomerSubscriptions(
                new SdkRequests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);
            return (IReadOnlyList<Sdk.Subscription>)list.Select(s => s.Subscription).OfType<Sdk.Subscription>().ToList();
        });

    private async Task<Sdk.Subscription?> FindLiveOnPlanAsync(int customerId, string handle, CancellationToken ct) =>
        (await ListSubscriptionsOf(customerId, ct)).FirstOrDefault(s => HandleOf(s) == handle && IsLive(s));

    /// <summary>Ownership: the id must be in the caller's own list; anything else is a 404.</summary>
    private async Task<Sdk.Subscription> RequireOwnedAsync(Subscriber who, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(who.Reference, ct);
        var owned = customerId is null ? null : (await ListSubscriptionsOf(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
        if (owned is null)
        {
            _logger.LogWarning("Subscription {Id} not found for {Reference}.", subscriptionId, who.Reference);
            throw new SubscriptionException(404, "Subscription not found.");
        }
        return owned;
    }

    private static string? HandleOf(Sdk.Subscription s) => s.Product?.Handle;

    private static readonly string[] NonLive =
    {
        SdkEnums.SubscriptionState.Canceled.Value, SdkEnums.SubscriptionState.Expired.Value,
        SdkEnums.SubscriptionState.FailedToCreate.Value, SdkEnums.SubscriptionState.TrialEnded.Value,
        SdkEnums.SubscriptionState.OnHold.Value,
    };

    private static bool IsLive(Sdk.Subscription s) => s.State is not null && !NonLive.Contains(s.State.Value);
    private static bool IsCanceled(Sdk.Subscription s) => s.State is not null && s.State.Value == SdkEnums.SubscriptionState.Canceled.Value;

    private static SubscriptionDto ToDto(Sdk.Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.Value,
        NextBillingAt = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    // ================= turns, settle, error translation =================

    private static async Task<T> TakeTurn<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = Turns[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)Turns.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    /// <summary>A provider 4xx/5xx answer to a write, with the detail the typed body carried.</summary>
    private sealed class Refusal : Exception
    {
        public HttpStatusCode Status { get; }
        public string? Detail { get; }
        public Refusal(HttpStatusCode status, string? detail, Exception inner) : base("provider refusal", inner)
        {
            Status = status;
            Detail = detail;
        }
    }

    /// <summary>
    /// Runs a write once. A dropped connection / timeout / unreadable 2xx (outcome unknown), and - when asked -
    /// a refusal, are settled by one proof read: a match is the success; otherwise the error stands
    /// (a 5xx "outcome unknown" for a dropped call). The write is never sent twice.
    /// </summary>
    private async Task<T> Settle<T>(string op, Func<CancellationToken, Task<T>> write,
        Func<CancellationToken, Task<T?>> prove, bool proveOnRefusal, Budget budget) where T : class
    {
        try
        {
            return await write(budget.Write);
        }
        catch (SubscriptionException) { throw; }
        catch (Refusal r)
        {
            _logger.LogWarning("Maxio refused '{Op}' with {Status}: {Detail}", op, (int)r.Status, r.Detail);
            if (proveOnRefusal && (int)r.Status is 422 or 409)
            {
                var found = await TryProve(op, prove, budget);
                if (found is not null) return found;
            }
            throw Translate(op, r.Status, r.Detail, r);
        }
        catch (ResponseDeserializationException e) when ((int)e.StatusCode is >= 200 and < 300)
        {
            _logger.LogError(e, "Maxio '{Op}' returned an unreadable success body; outcome unknown.", op);
            var found = await TryProve(op, prove, budget);
            if (found is not null) return found;
            throw new SubscriptionException(502, "The outcome of the request is unknown; please check your subscriptions.", e);
        }
        catch (ApiException e)
        {
            _logger.LogWarning(e, "Maxio '{Op}' failed with {Status}.", op, (int)e.StatusCode);
            throw Translate(op, e.StatusCode, null, e);
        }
        catch (SdkConnectionException e) // includes SdkTimeoutException
        {
            _logger.LogError(e, "Maxio '{Op}' did not complete; outcome unknown.", op);
            var found = await TryProve(op, prove, budget);
            if (found is not null) return found;
            throw new SubscriptionException(502, "The outcome of the request is unknown; please check your subscriptions.", e);
        }
        catch (AuthSchemeException e)
        {
            _logger.LogError(e, "Maxio credentials unusable during '{Op}'.", op);
            throw new SubscriptionException(502, "Billing provider unavailable.", e);
        }
        catch (OperationCanceledException e) when (budget.Write.IsCancellationRequested)
        {
            var found = await TryProve(op, prove, budget);
            if (found is not null) return found;
            throw new SubscriptionException(504, "The outcome of the request is unknown; please check your subscriptions.", e);
        }
    }

    private async Task<T?> TryProve<T>(string op, Func<CancellationToken, Task<T?>> prove, Budget budget) where T : class
    {
        try
        {
            // a fresh short window: the write budget may be what just ran out
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await prove(cts.Token);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Proof read after '{Op}' failed.", op);
            return null;
        }
    }

    private async Task<T> GuardRead<T>(string op, Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (SubscriptionException) { throw; }
        catch (ResponseDeserializationException e)
        {
            _logger.LogError(e, "Maxio '{Op}' returned an unreadable body.", op);
            throw new SubscriptionException(502, "Billing provider returned an unreadable response.", e);
        }
        catch (ApiException e)
        {
            _logger.LogWarning(e, "Maxio '{Op}' failed with {Status}.", op, (int)e.StatusCode);
            throw Translate(op, e.StatusCode, null, e);
        }
        catch (SdkTimeoutException e)
        {
            _logger.LogError(e, "Maxio '{Op}' timed out.", op);
            throw new SubscriptionException(504, "Billing provider timed out.", e);
        }
        catch (SdkConnectionException e)
        {
            _logger.LogError(e, "Maxio '{Op}' unreachable.", op);
            throw new SubscriptionException(502, "Billing provider unreachable.", e);
        }
        catch (AuthSchemeException e)
        {
            _logger.LogError(e, "Maxio credentials unusable during '{Op}'.", op);
            throw new SubscriptionException(502, "Billing provider unavailable.", e);
        }
    }

    private static SubscriptionException Translate(string op, HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        // Our credentials / quota are not the caller's fault.
        if (code is 401 or 403) return new SubscriptionException(502, "Billing provider unavailable.", inner);
        if (code == 429) return new SubscriptionException(503, "Billing provider is busy; try again later.", inner);
        if (code is >= 400 and < 500)
            return new SubscriptionException(code, string.IsNullOrWhiteSpace(detail) ? $"The billing provider rejected the request ({op})." : detail!, inner);
        return new SubscriptionException(502, "Billing provider error.", inner);
    }
}
