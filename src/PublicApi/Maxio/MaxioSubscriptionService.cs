using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place that talks to Maxio Advanced Billing. Maxio is the system of record: nothing is persisted locally.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    /// <summary>Fallback plan for POST /api/subscriptions without a plan handle (validated against the live plan list).</summary>
    public const string DefaultPlanHandle = "eshop-pro";

    private const string CustomerReferencePrefix = "eshop-user-";
    private const int PerPage = 200;
    private const int MaxPages = 25;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionService> _log;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> users, Converge converge, ILogger<MaxioSubscriptionService> log)
    {
        _client = client;
        _settings = settings.Value;
        _users = users;
        _converge = converge;
        _log = log;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanList> ListPlansAsync(CancellationToken ct) => Guard("list-plans", async () =>
    {
        using var cts = Budget(ct, write: false);
        return await ReadPlansAsync(cts.Token);
    });

    private async Task<PlanList> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct);
            foreach (var p in items.Select(i => i.Product).Where(p => p is { Handle: not null } && p.ArchivedAt is null))
            {
                plans.Add(new PlanDto
                {
                    Handle = p!.Handle!, Name = p.Name, Description = p.Description,
                    Price = (p.PriceInCents ?? 0) / 100m, Interval = p.Interval, IntervalUnit = p.IntervalUnit?.Value,
                });
            }
            if (items.Count < PerPage) break;
        }
        return new PlanList { Plans = plans, Truncated = truncated };
    }

    private async Task<PlanDto> RequireOfferedPlan(string handle, CancellationToken ct)
    {
        var list = await ReadPlansAsync(ct);
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (list.Truncated) throw new SubscriptionException(503, "The plan list could not be fully read; try again.");
        throw new SubscriptionException(400, $"'{handle}' is not an available subscription plan.");
    }

    // ------------------------------------------------------------ subscribe

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) =>
        Guard("subscribe", async () =>
        {
            var handle = string.IsNullOrWhiteSpace(planHandle) ? DefaultPlanHandle : planHandle.Trim();
            // Writes run on the budget alone: a caller hang-up must not cut a write Maxio is carrying out.
            using var cts = Budget(CancellationToken.None, write: true);
            var token = cts.Token;

            await RequireOfferedPlan(handle, token);
            var (user, customerRef) = await ResolveUser(userName);
            var customer = await EnsureCustomer(user, customerRef, token);
            var subRef = $"{customerRef}:{handle}";

            var sub = await _converge.Once(subRef,
                async c => (await FindLiveByReference(customer.Id!.Value, subRef, c, mustBeComplete: true)),
                async c =>
                {
                    var resp = await _client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = handle,
                                    CustomerReference = customerRef,
                                    Reference = subRef,
                                    // Plans need no stored payment method: bill by invoice, never by card capture.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        }, NoRetry, c);
                    return resp.Subscription ?? throw new SubscriptionException(502, "Billing returned an empty subscription.");
                }, token);

            _log.LogInformation("Subscribed user {UserId} to {Plan} (subscription {SubscriptionId}, state {State})",
                user.Id, handle, sub.Id, sub.State?.Value);
            return ToDto(sub);
        });

    private bool IsLive(MaxioAdvancedBilling.Models.Subscription s) =>
        s.State is { } st && st != SubscriptionState.Canceled && st != SubscriptionState.Expired && st != SubscriptionState.FailedToCreate;

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindLiveByReference(int customerId, string subRef, CancellationToken ct, bool mustBeComplete)
    {
        var (subs, truncated) = await ListCustomerSubscriptions(customerId, ct);
        var match = subs.FirstOrDefault(s => s.Reference == subRef && IsLive(s));
        if (match is null && truncated && mustBeComplete)
            throw new SubscriptionException(503, "Existing subscriptions could not be fully read; try again.");
        return match;
    }

    // ------------------------------------------------------- my subscriptions

    public Task<SubscriptionList> ListMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Guard("my-subscriptions", async () =>
        {
            using var cts = Budget(ct, write: false);
            var (_, customerRef) = await ResolveUser(userName);
            var customer = await FindCustomer(customerRef, cts.Token);
            if (customer?.Id is null) return new SubscriptionList();
            var (subs, truncated) = await ListCustomerSubscriptions(customer.Id.Value, cts.Token);
            return new SubscriptionList
            {
                Subscriptions = subs.Where(InConfiguredFamily).Select(ToDto).ToList(),
                Truncated = truncated,
            };
        });

    private bool InConfiguredFamily(MaxioAdvancedBilling.Models.Subscription s) =>
        s.Product?.ProductFamily?.Handle == _settings.ProductFamilyHandle;

    private async Task<(List<MaxioAdvancedBilling.Models.Subscription> Subs, bool Truncated)> ListCustomerSubscriptions(int customerId, CancellationToken ct)
    {
        var all = new List<MaxioAdvancedBilling.Models.Subscription>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) return (all, true);
            var items = await _client.Subscriptions.ListSubscriptions(
                new MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest
                {
                    CustomerId = customerId, Page = page, PerPage = PerPage,
                }, cancellationToken: ct);
            all.AddRange(items.Select(i => i.Subscription).Where(s => s is not null)!);
            if (items.Count < PerPage) return (all, false);
        }
    }

    // --------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guard("switch", async () =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new SubscriptionException(400, "planHandle is required.");
            var target = planHandle.Trim();
            using var cts = Budget(CancellationToken.None, write: true);
            var token = cts.Token;

            var (user, customerRef) = await ResolveUser(userName);
            var current = await ReadOwned(subscriptionId, customerRef, token);
            await RequireOfferedPlan(target, token);
            if (current.Product?.Handle == target) return ToDto(current);   // already there: success

            var result = await _converge.Once($"switch:{subscriptionId}:{target}",
                async c =>
                {
                    var s = await ReadSubscription(subscriptionId, c);
                    return s?.Product?.Handle == target ? s : null;
                },
                async c =>
                {
                    var resp = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = target },
                            },
                        }, NoRetry, c);
                    return resp.Subscription ?? throw new SubscriptionException(502, "Billing returned an empty subscription.");
                }, token);

            _log.LogInformation("Switched subscription {SubscriptionId} of user {UserId} to {Plan}", subscriptionId, user.Id, target);
            return ToDto(result);
        });

    // --------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Guard("cancel", async () =>
        {
            using var cts = Budget(CancellationToken.None, write: true);
            var token = cts.Token;
            var (user, customerRef) = await ResolveUser(userName);
            var current = await ReadOwned(subscriptionId, customerRef, token);
            if (current.State == SubscriptionState.Canceled) return ToDto(current);

            var result = await _converge.Once($"cancel:{subscriptionId}",
                async c =>
                {
                    var s = await ReadSubscription(subscriptionId, c);
                    return s?.State == SubscriptionState.Canceled ? s : null;
                },
                async c =>
                {
                    var resp = await _client.SubscriptionStatus.CancelSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                        }, NoRetry, c);
                    return resp.Subscription ?? throw new SubscriptionException(502, "Billing returned an empty subscription.");
                }, token);

            _log.LogInformation("Canceled subscription {SubscriptionId} of user {UserId}", subscriptionId, user.Id);
            return ToDto(result);
        });

    // -------------------------------------------------------------- helpers

    private async Task<MaxioAdvancedBilling.Models.Subscription?> ReadSubscription(int id, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return resp.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    /// <summary>Reads a subscription and proves it belongs to the caller; anything else is a 404.</summary>
    private async Task<MaxioAdvancedBilling.Models.Subscription> ReadOwned(int id, string customerRef, CancellationToken ct)
    {
        var s = await ReadSubscription(id, ct);
        if (s?.Customer?.Reference != customerRef) throw new SubscriptionException(404, "Subscription not found.");
        return s;
    }

    private async Task<(ApplicationUser User, string CustomerRef)> ResolveUser(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        if (user is null) throw new SubscriptionException(401, "Unknown user.");
        return (user, CustomerReferencePrefix + user.Id);
    }

    private async Task<Customer?> FindCustomer(string customerRef, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = customerRef }, cancellationToken: ct);
            return resp.Customer.Reference == customerRef ? resp.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private Task<Customer> EnsureCustomer(ApplicationUser user, string customerRef, CancellationToken ct) =>
        _converge.Once(customerRef,
            c => FindCustomer(customerRef, c),
            async c =>
            {
                var email = user.Email ?? user.UserName ?? "unknown@example.invalid";
                var local = email.Split('@')[0];
                var parts = local.Split(new[] { '.', '_', '-' }, 2, StringSplitOptions.RemoveEmptyEntries);
                var resp = await _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = parts.Length > 0 ? parts[0] : "Shopper",
                                LastName = parts.Length > 1 ? parts[1] : "eShopOnWeb",
                                Email = email,
                                Reference = customerRef,
                            },
                        },
                    }, NoRetry, c);
                return resp.Customer;
            }, ct);

    private CancellationTokenSource Budget(CancellationToken ct, bool write)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds * (write ? 3 : 2)));
        return cts;
    }

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0) / 100m,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>One translation ladder: every SDK failure becomes a caller-safe SubscriptionException.</summary>
    private async Task<T> Guard<T>(string op, Func<Task<T>> body)
    {
        try { return await body(); }
        catch (SubscriptionException) { throw; }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var m))
        { throw Upstream(op, ex, string.Join("; ", m.Errors)); }
        catch (ApiException<MigrateSubscriptionProductError> ex) when (ex.Error.TryGetErrorListResponseModel(out var m))
        { throw Upstream(op, ex, string.Join("; ", m.Errors)); }
        catch (ResponseDeserializationException ex)
        { throw Upstream(op, ex, null); }
        catch (ApiException ex)
        { throw Upstream(op, ex, null); }
        catch (SdkTimeoutException ex)
        {
            _log.LogWarning(ex, "Maxio {Op} timed out", op);
            throw new SubscriptionException(504, "Billing did not answer in time; the request may or may not have completed - check your subscriptions.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogWarning(ex, "Maxio {Op} unreachable", op);
            throw new SubscriptionException(503, "Billing is unreachable; the request may or may not have completed - check your subscriptions.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or unusable");
            throw new SubscriptionException(502, "Billing is unavailable.", ex);
        }
    }

    private SubscriptionException Upstream(string op, ApiException ex, string? detail)
    {
        _log.LogWarning("Maxio {Op} failed with HTTP {Status}: {Detail}", op, (int)ex.StatusCode, detail ?? ex.GetType().Name);
        var code = (int)ex.StatusCode;
        return code switch
        {
            404 => new SubscriptionException(404, "Not found.", ex),
            422 or 400 => new SubscriptionException(422, detail is null ? "Billing rejected the request." : "Billing rejected the request: " + detail, ex),
            _ => new SubscriptionException(502, "Billing is unavailable.", ex),
        };
    }
}
