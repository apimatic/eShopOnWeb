using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Subscription billing backed by Maxio Advanced Billing (system of record; nothing stored locally).</summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 100;
    private const string Currency = "USD";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Settle _settle;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Settle settle,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settle = settle;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------- public surface ----------

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct) =>
        Run("list-plans", ct, linkCaller: true, budget => LoadPlansAsync(budget));

    public Task<SubscriptionList> ListMineAsync(Subscriber subscriber, CancellationToken ct) =>
        Run("list-mine", ct, linkCaller: true, async budget =>
        {
            var customerId = await FindCustomerIdAsync(subscriber, budget);
            if (customerId is null) return new SubscriptionList([], false);
            var (subs, truncated) = await ListCustomerSubscriptionsAsync(customerId.Value, budget);
            return new SubscriptionList(subs.Select(Map).ToList(), truncated);
        });

    public Task<SubscriptionSummary> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken ct) =>
        Run("subscribe", ct, linkCaller: false, async budget =>
        {
            await RequireLegalPlanAsync(planHandle, budget);
            var customerId = await EnsureCustomerAsync(subscriber, budget);

            var sub = await Refusing<Subscription, CreateSubscriptionError>(() => _settle.Once($"{subscriber.UserId}:subscribe:{planHandle}",
                async c =>
                {
                    var (subs, truncated) = await ListCustomerSubscriptionsAsync(customerId, c);
                    var held = subs.FirstOrDefault(s => IsLive(s) && IsPlan(s, planHandle));
                    if (held is null && truncated)
                        throw new SubscriptionException(503, "Your subscriptions could not be fully read; try again later.");
                    return held;
                },
                async (once, c) =>
                {
                        var r = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var method) ? method : null,
                                }
                            }
                        }, requestOptions: once, cancellationToken: c);
                        return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, budget), e => e.TryGetErrorListResponseModel(out var m) ? m.Errors : null);

            _logger.LogInformation("Subscription {SubscriptionId} held by user for plan {Plan} (state {State})", sub.Id, planHandle, sub.State?.Value);
            return Map(sub);
        });

    public Task<SubscriptionSummary> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run("switch", ct, linkCaller: false, async budget =>
        {
            await RequireLegalPlanAsync(planHandle, budget);
            var customerId = await RequireCustomerAsync(subscriber, budget);
            var current = await ReadOwnedAsync(customerId, subscriptionId, budget);
            if (!IsLive(current))
                throw new SubscriptionException(409, "That subscription has ended and cannot be switched.");

            var sub = await Refusing<Subscription, MigrateSubscriptionProductError>(() => _settle.Once($"{subscriber.UserId}:sub:{subscriptionId}",
                async c =>
                {
                    var s = await ReadOwnedAsync(customerId, subscriptionId, c);
                    return IsLive(s) && IsPlan(s, planHandle) ? s : null;
                },
                async (once, c) =>
                {
                        var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                            }
                        }, requestOptions: once, cancellationToken: c);
                        return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, budget), e => e.TryGetErrorListResponseModel(out var m) ? m.Errors : null);

            _logger.LogInformation("Subscription {SubscriptionId} switched to plan {Plan}", subscriptionId, planHandle);
            return Map(sub);
        });

    public Task<SubscriptionSummary> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken ct) =>
        Run("cancel", ct, linkCaller: false, async budget =>
        {
            var customerId = await RequireCustomerAsync(subscriber, budget);
            await ReadOwnedAsync(customerId, subscriptionId, budget);

            var sub = await Refusing<Subscription, CancelSubscriptionError>(() => _settle.Once($"{subscriber.UserId}:sub:{subscriptionId}",
                async c =>
                {
                    var s = await ReadOwnedAsync(customerId, subscriptionId, c);
                    return IsLive(s) ? null : s;
                },
                async (once, c) =>
                {
                        var r = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                        }, requestOptions: once, cancellationToken: c);
                        return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, budget), e => null);

            _logger.LogInformation("Subscription {SubscriptionId} cancelled (state {State})", subscriptionId, sub.State?.Value);
            return Map(sub);
        });

    // ---------- plans ----------

    private async Task<SubscriptionPlanList> LoadPlansAsync(CancellationToken ct)
    {
        var (products, truncated) = await ReadAllAsync(async page =>
        {
            try
            {
                return await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when ((int)ex.StatusCode == 404)
            {
                throw new SubscriptionException(502, "The configured product family was not found at the billing provider.", ex);
            }
        }, r => r.Product);

        var plans = products
            .Where(p => !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description,
                (p.PriceInCents ?? 0) / 100m, Currency, p.Interval, p.IntervalUnit?.Value))
            .ToList();
        return new SubscriptionPlanList(plans, truncated);
    }

    /// <summary>Cross-operation invariant: a plan handle must be one listed for the configured family.</summary>
    private async Task RequireLegalPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var list = await LoadPlansAsync(ct);
        if (list.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (list.Truncated)
            throw new SubscriptionException(503, "The plan catalog is too large to validate right now.");
        throw new SubscriptionException(400,
            $"Unknown plan '{planHandle}'. Available plans: {string.Join(", ", list.Plans.Select(p => p.Handle))}.");
    }

    // ---------- customer ----------

    private async Task<int?> FindCustomerIdAsync(Subscriber s, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = s.UserId }, cancellationToken: ct);
            return r.Customer.Reference == s.UserId ? r.Customer.Id : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> RequireCustomerAsync(Subscriber s, CancellationToken ct) =>
        await FindCustomerIdAsync(s, ct) ?? throw new SubscriptionException(404, "Subscription not found.");

    private async Task<int> EnsureCustomerAsync(Subscriber s, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(s.Email))
            throw new SubscriptionException(400, "Your account has no email address, which is required to subscribe.");

        var customer = await Refusing<Customer, CreateCustomerError>(() => _settle.Once($"{s.UserId}:customer",
            async c =>
            {
                var id = await FindCustomerIdAsync(s, c);
                return id is null ? null : new Customer { Id = id, Reference = s.UserId };
            },
            async (once, c) =>
            {
                var local = s.Email.Split('@')[0];
                {
                    var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                                LastName = "Customer",
                                Email = s.Email,
                                Reference = s.UserId,
                            }
                        }
                    }, requestOptions: once, cancellationToken: c);
                    return r.Customer;
                }
            }, ct), e => null);

        return customer.Id ?? throw new SubscriptionException(502, "Billing provider returned a customer without an id.");
    }

    // ---------- subscriptions ----------

    private async Task<(List<Subscription> Items, bool Truncated)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        return await ReadAllAsync(page => _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
        {
            CustomerId = customerId,
            Page = page,
            PerPage = PerPage,
        }, cancellationToken: ct), r => r.Subscription);
    }

    /// <summary>Reads a subscription and enforces that the caller's customer owns it (404 otherwise).</summary>
    private async Task<Subscription> ReadOwnedAsync(int customerId, int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            var sub = r.Subscription;
            if (sub is null || sub.Customer?.Id != customerId)
                throw new SubscriptionException(404, "Subscription not found.");
            return sub;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SubscriptionException(404, "Subscription not found.");
        }
    }

    // ---------- helpers ----------

    /// <summary>Runs a Settle-wrapped write; a provider refusal that survives Settle's re-find becomes a caller-facing failure.</summary>
    private async Task<T> Refusing<T, TError>(Func<Task<T>> call, Func<TError, IReadOnlyList<string>?> details)
        where TError : ApiError
    {
        try { return await call(); }
        catch (ApiException<TError> ex) { throw Refusal(ex, details(ex.Error)); }
    }

    private async Task<(List<TItem> Items, bool Truncated)> ReadAllAsync<TResp, TItem>(
        Func<int, Task<IReadOnlyList<TResp>>> readPage, Func<TResp, TItem?> pick) where TItem : class
    {
        var items = new List<TItem>();
        for (var page = 1; page <= _settings.MaxPages; page++)
        {
            var rows = await readPage(page);
            items.AddRange(rows.Select(pick).Where(i => i is not null)!);
            if (rows.Count < PerPage) return (items, false);
        }
        return (items, true);
    }

    private static bool IsLive(Subscription s) =>
        s.State is null ||
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate);

    private static bool IsPlan(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static SubscriptionSummary Map(Subscription s) => new(
        s.Id ?? 0, s.Product?.Handle, s.Product?.Name,
        (s.ProductPriceInCents ?? s.Product?.PriceInCents) is { } cents ? cents / 100m : null,
        s.State?.Value ?? "unknown", IsLive(s) ? s.NextAssessmentAt : null, s.CanceledAt);

    private SubscriptionException Refusal(ApiException ex, IReadOnlyList<string>? messages)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio refused {Method} with status {Status}: {Messages}", ex.Method, status, messages is null ? "(no detail)" : string.Join("; ", messages));
        return ToCallerFailure(ex, messages);
    }

    private static SubscriptionException ToCallerFailure(ApiException ex, IReadOnlyList<string>? messages)
    {
        var status = (int)ex.StatusCode;
        if (status is 401 or 403) return new SubscriptionException(502, "Billing provider unavailable.", ex);
        if (status == 429) return new SubscriptionException(503, "Billing provider is busy; try again shortly.", ex);
        if (status >= 400 && status < 500)
        {
            var detail = messages is { Count: > 0 } ? string.Join("; ", messages) : "The billing provider refused the request.";
            return new SubscriptionException(status == 404 ? 404 : 422, detail, ex);
        }
        return new SubscriptionException(502, "Billing provider error.", ex);
    }

    /// <summary>Single catch ladder: every failure kind becomes a SubscriptionException with a caller-safe message.</summary>
    private async Task<T> Run<T>(string op, CancellationToken caller, bool linkCaller, Func<CancellationToken, Task<T>> body)
    {
        // Reads stop when the caller hangs up; writes run on the budget alone so a hang-up never cuts one in flight.
        using var cts = linkCaller ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
        cts.CancelAfter(_settings.CallBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (caller.IsCancellationRequested && linkCaller) { throw; }
        catch (OperationCanceledException ex)
        {
            _logger.LogError("Maxio {Op} exceeded its {Budget} budget", op, _settings.CallBudget);
            throw new SubscriptionException(504, "The billing provider did not answer in time.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Op}: unreadable response (status {Status})", op, (int)ex.StatusCode);
            throw new SubscriptionException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio {Op}: provider status {Status}", op, (int)ex.StatusCode);
            throw ToCallerFailure(ex, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Op}: timed out", op);
            throw new SubscriptionException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Op}: unreachable", op);
            throw new SubscriptionException(503, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Op}: credentials missing or rejected", op);
            throw new SubscriptionException(502, "Billing provider unavailable.", ex);
        }
    }
}
