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
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SubscriptionsRequests = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The single place that talks to Maxio. Maxio is the system of record: nothing is stored locally;
/// every repeat / race / dropped call is settled against Maxio's own state (see <see cref="Converge"/>).
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const int MaxPlanPages = 10;
    private const int PlanPageSize = 200;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    // Writes are never resent by the SDK; the app owns reconciliation.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Converge converge, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _logger = logger;
    }

    private string FamilyRef => "handle:" + _settings.ProductFamilyHandle!.Trim();

    // ---------- public operations ----------

    public async Task<(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(ct);
        var (products, truncated) = await Guard(() => ReadOfferedAsync(cts.Token), "list plans");
        return (products.Select(ToPlanDto).ToList(), truncated);
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        // Reads honour the caller's abort; the write section runs on the budget alone.
        var plan = await EnsureOfferedAsync(planHandle, ct);

        using var cts = Budget(CancellationToken.None);
        var sub = await Guard(async () =>
        {
            var customer = await EnsureCustomerAsync(userName, cts.Token);
            var customerId = customer.Id!.Value;
            return await _converge.Once<Subscription>($"subscribe:{userName}:{planHandle}",
                async c => (await ListFamilySubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => IsHandle(s, planHandle) && IsLive(s)),
                async c =>
                {
                    var resp = await _client.Subscriptions.CreateSubscription(
                        new SubscriptionsRequests.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    // No payment method is captured in this flow, so no signup charge may be attempted:
                                    // the first billing is one plan interval out (rule createSubscription.42).
                                    NextBillingAt = FirstBillingDate(plan),
                                }
                            }
                        }, NoRetry, c);
                    return resp.Subscription ?? throw new SubscriptionException(502, "Billing system returned no subscription.");
                }, cts.Token);
        }, "subscribe");

        _logger.LogInformation("Subscribe ok: user={User} plan={Plan} subscription={Id} state={State}",
            userName, planHandle, sub.Id, sub.State?.Value);
        return ToDto(sub);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct)
    {
        using var cts = Budget(ct);
        return await Guard(async () =>
        {
            var customer = await FindCustomerAsync(userName, cts.Token);
            if (customer?.Id is not int id) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListFamilySubscriptionsAsync(id, cts.Token);
            return subs.Select(ToDto).ToList();
        }, "list subscriptions");
    }

    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string newPlanHandle, CancellationToken ct)
    {
        await EnsureOfferedAsync(newPlanHandle, ct);

        using var cts = Budget(CancellationToken.None);
        var sub = await Guard(async () =>
        {
            var (customerId, owned) = await RequireOwnedAsync(userName, subscriptionId, cts.Token);
            if (IsHandle(owned, newPlanHandle)) return owned; // already there
            if (!(owned.State == SubscriptionState.Active || owned.State == SubscriptionState.Trialing))
                throw new SubscriptionException(409, "Only an active subscription can be switched to another plan.");

            return await _converge.Once<Subscription>($"switch:{userName}:{subscriptionId}:{newPlanHandle}",
                async c => (await ListFamilySubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => s.Id == subscriptionId && IsHandle(s, newPlanHandle)),
                async c =>
                {
                    // UpdateSubscription (not MigrateSubscriptionProduct): the product changes at once and the new
                    // price is charged at the normal start of the next period (rule updateSubscription.9), so a
                    // switch never needs a payment method on file.
                    var resp = await _client.Subscriptions.UpdateSubscription(
                        new SubscriptionsRequests.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = newPlanHandle }
                            }
                        }, NoRetry, c);
                    return resp.Subscription ?? throw new SubscriptionException(502, "Billing system returned no subscription.");
                }, cts.Token);
        }, "switch plan");

        _logger.LogInformation("Switch ok: user={User} subscription={Id} plan={Plan}", userName, subscriptionId, newPlanHandle);
        return ToDto(sub);
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        using var cts = Budget(CancellationToken.None);
        var sub = await Guard(async () =>
        {
            var (customerId, owned) = await RequireOwnedAsync(userName, subscriptionId, cts.Token);
            if (owned.State == SubscriptionState.Canceled) return owned;

            return await _converge.Once<Subscription>($"cancel:{userName}:{subscriptionId}",
                async c => (await ListFamilySubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.State == SubscriptionState.Canceled),
                async c =>
                {
                    var resp = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, c);
                    return resp.Subscription ?? throw new SubscriptionException(502, "Billing system returned no subscription.");
                }, cts.Token);
        }, "cancel");

        _logger.LogInformation("Cancel ok: user={User} subscription={Id} state={State}", userName, subscriptionId, sub.State?.Value);
        return ToDto(sub);
    }

    // ---------- helpers ----------

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    /// <summary>Offered plans = unarchived products of the configured family. Cross-operation invariant for subscribe/switch.</summary>
    private async Task<Product> EnsureOfferedAsync(string handle, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var (products, truncated) = await Guard(() => ReadOfferedAsync(cts.Token), "list plans");
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (match is not null) return match;
        if (truncated)
            throw new SubscriptionException(503, "Plan catalog could not be fully read; try again later.");
        throw new SubscriptionException(400, $"'{handle}' is not an available plan.");
    }

    private static DateTimeOffset FirstBillingDate(Product plan)
    {
        var n = Math.Max(plan.Interval ?? 1, 1);
        var now = DateTimeOffset.UtcNow;
        return plan.IntervalUnit == IntervalUnit.Day ? now.AddDays(n) : now.AddMonths(n);
    }

    private async Task<(List<Product> Products, bool Truncated)> ReadOfferedAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = FamilyRef, Page = page, PerPage = PlanPageSize },
                cancellationToken: ct);
            foreach (var r in items)
                if (r.Product is { Handle: { Length: > 0 } } p && p.ArchivedAt is null) all.Add(p);
            if (items.Count < PlanPageSize) return (all, false);
        }
        return (all, true);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var c = resp.Customer;
            return c is { Id: not null } && string.Equals(c.Reference, reference, StringComparison.Ordinal) ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var customer = await _converge.Once<Customer>($"customer:{userName}",
            c => FindCustomerAsync(userName, c),
            async c =>
            {
                // eShopOnWeb user names are e-mail addresses; the token carries nothing else about the person.
                var local = userName.Split('@')[0];
                var resp = await _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "eShopOnWeb",
                            Email = userName,
                            Reference = userName,
                        }
                    }
                }, NoRetry, c);
                return resp.Customer ?? throw new SubscriptionException(502, "Billing system returned no customer.");
            }, ct);
        if (customer.Id is null) throw new SubscriptionException(502, "Billing system returned a customer without an id.");
        return customer;
    }

    private async Task<List<Subscription>> ListFamilySubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var resp = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return resp.Select(r => r.Subscription)
            .Where(s => s?.Id is not null && InFamily(s))
            .Select(s => s!)
            .ToList();
    }

    /// <summary>Ownership invariant: the id must be in the caller's own subscription list; otherwise 404 (no existence oracle).</summary>
    private async Task<(int CustomerId, Subscription Sub)> RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(userName, ct);
        if (customer?.Id is not int customerId) throw NotFound();
        var subs = await ListFamilySubscriptionsAsync(customerId, ct);
        var sub = subs.FirstOrDefault(s => s.Id == subscriptionId);
        return sub is null ? throw NotFound() : (customerId, sub);
    }

    private static SubscriptionException NotFound() => new(404, "Subscription not found.");

    private bool InFamily(Subscription? s) =>
        string.Equals(s?.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle!.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsHandle(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static bool IsLive(Subscription s)
    {
        var st = s.State;
        return !(st == SubscriptionState.Canceled || st == SubscriptionState.Expired
                 || st == SubscriptionState.FailedToCreate || st == SubscriptionState.TrialEnded);
    }

    private static SubscriptionPlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents is long c ? c / 100m : null,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.Product?.PriceInCents,
        Price = s.Product?.PriceInCents is long c ? c / 100m : null,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>The one catch ladder: Maxio / transport failures become caller-safe SubscriptionExceptions.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call, string op)
    {
        try { return await call(); }
        catch (SubscriptionException) { throw; }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            var status = (int)ex.StatusCode;
            var detail = Describe(ex);
            _logger.LogWarning("Maxio refused {Op}: HTTP {Status} {Detail}", op, status, detail);
            // 401/403/429 are our credentials/quota, not the caller's fault.
            if (status is 401 or 403) throw new SubscriptionException(502, "Billing system unavailable.", ex);
            if (status == 429) throw new SubscriptionException(503, "Billing system is busy; try again shortly.", ex);
            if (status == 404) throw new SubscriptionException(404, "Not found in the billing system.", ex);
            if (status is >= 400 and < 500) throw new SubscriptionException(status == 422 ? 422 : 409, $"Billing system refused the request: {detail}", ex);
            throw new SubscriptionException(502, "Billing system error.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Unreadable Maxio response during {Op} (HTTP {Status})", op, (int)ex.StatusCode);
            throw new SubscriptionException(502, "Billing system returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out during {Op}; outcome unknown", op);
            throw new SubscriptionException(504, "Billing system did not answer in time; check your subscriptions before retrying.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable during {Op}; outcome unknown", op);
            throw new SubscriptionException(502, "Billing system unreachable; check your subscriptions before retrying.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing/rejected during {Op}", op);
            throw new SubscriptionException(502, "Billing system unavailable.", ex);
        }
    }

    private static string Describe(ApiException ex)
    {
        try
        {
            switch (ex)
            {
                case ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e:
                    return e.Error.Match(onErrorListResponseModel: m => string.Join("; ", m.Errors ?? []), otherwise: r => Trunc(r.ReadAsString()));
                case ApiException<MaxioAdvancedBilling.Errors.UpdateSubscriptionError> e:
                    return e.Error.Match(onErrorListResponseModel: m => string.Join("; ", m.Errors ?? []), otherwise: r => Trunc(r.ReadAsString()));
                case ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> e:
                    return e.Error.Match(onCustomerErrorResponseModel: m => Trunc(m.Errors?.ToString()), otherwise: r => Trunc(r.ReadAsString()));
                case ApiException<RawError> e:
                    return Trunc(e.Error.ReadAsString());
            }
        }
        catch { /* fall through */ }
        return $"HTTP {(int)ex.StatusCode}";
    }

    private static string Trunc(string? s) => s is null ? "" : s.Length <= 300 ? s : s[..300];
}
