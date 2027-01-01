using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio Advanced Billing implementation. Maxio is the system of record: nothing is stored locally; the
/// eShop user is linked to the Maxio customer through the customer "reference" (= user id).
/// Every write settles against Maxio's own record (see <see cref="Converge"/>).
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly string _familyHandle;
    private readonly ILogger<MaxioSubscriptionService> _log;
    // Maxio allows 4 simultaneous calls per site.
    private static readonly SemaphoreSlim Gate = new(4, 4);

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioOptions> options, ILogger<MaxioSubscriptionService> log)
    {
        _client = client;
        _converge = converge;
        _familyHandle = options.Value.ProductFamilyHandle!;
        _log = log;
    }

    // ---- public operations ------------------------------------------------------------------------------

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct) =>
        Guard(false, ct, "ListPlans", async t => await LoadPlansAsync(t));

    public Task<SubscriptionView> SubscribeAsync(SubscriberIdentity who, string planHandle, CancellationToken ct) =>
        Guard(true, ct, "Subscribe", async t =>
        {
            var plan = await RequirePlanAsync(planHandle, t);
            var customerId = await EnsureCustomerAsync(who, t);

            var sub = await _converge.Once<Subscription>($"sub:{who.UserId}:{plan.Handle}",
                find: async c => await FindLiveSubscriptionAsync(customerId, plan.Handle, c),
                write: async c =>
                {
                    var resp = await Call(() => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    Reference = $"{who.UserId}:{plan.Handle}",
                                    // Plans need no payment method: invoice-based collection, nothing is auto-charged.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        }, cancellationToken: c), c);
                    return resp.Subscription ?? throw new BillingException(BillingFailure.Upstream, "Billing returned no subscription.");
                }, t, ex => _log.LogWarning(ex, "Subscribe settled against Maxio's record after {Error}", ex.GetType().Name));

            // Confirm with a read-back: the shopper is told what Maxio holds.
            var confirmed = sub.Id is int id ? await ReadSubscriptionAsync(id, t) ?? sub : sub;
            var view = ToView(confirmed);
            if (!IsLive(confirmed.State))
                throw new BillingException(BillingFailure.Rejected, $"The subscription was created but is in state '{view.State}', not active.");
            _log.LogInformation("Subscribed user {UserId} to {Plan}: subscription {SubscriptionId} {State}", who.UserId, plan.Handle, view.Id, view.State);
            return view;
        });

    public Task<IReadOnlyList<SubscriptionView>> ListSubscriptionsAsync(SubscriberIdentity who, CancellationToken ct) =>
        Guard<IReadOnlyList<SubscriptionView>>(false, ct, "ListSubscriptions", async t =>
        {
            var customer = await FindCustomerAsync(who.UserId, t);
            if (customer?.Id is not int customerId) return Array.Empty<SubscriptionView>();
            var subs = await Call(() => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t), t);
            return subs.Select(s => s.Subscription).Where(s => s != null && InFamily(s)).Select(s => ToView(s!)).ToList();
        });

    public Task<SubscriptionView> SwitchPlanAsync(SubscriberIdentity who, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guard(true, ct, "SwitchPlan", async t =>
        {
            var current = await RequireOwnedAsync(who, subscriptionId, t);
            var plan = await RequirePlanAsync(planHandle, t);
            if (!IsLive(current.State))
                throw new BillingException(BillingFailure.Conflict, "The subscription is not active and cannot change plan.");

            var result = await _converge.Once<Subscription>($"subid:{subscriptionId}",
                find: async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s != null && IsLive(s.State) && HandleEquals(s.Product?.Handle, plan.Handle) ? s : null;
                },
                write: async c =>
                {
                    var resp = await Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                            },
                        }, cancellationToken: c), c);
                    return resp.Subscription ?? throw new BillingException(BillingFailure.Upstream, "Billing returned no subscription.");
                }, t, ex => _log.LogWarning(ex, "Switch of subscription {SubscriptionId} settled against Maxio's record", subscriptionId));

            var view = ToView(result);
            _log.LogInformation("Subscription {SubscriptionId} of user {UserId} is on {Plan}", view.Id, who.UserId, view.PlanHandle);
            return view;
        });

    public Task<SubscriptionView> CancelAsync(SubscriberIdentity who, int subscriptionId, CancellationToken ct) =>
        Guard(true, ct, "Cancel", async t =>
        {
            await RequireOwnedAsync(who, subscriptionId, t);

            var result = await _converge.Once<Subscription>($"subid:{subscriptionId}",
                find: async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s != null && s.State == SubscriptionState.Canceled ? s : null;
                },
                write: async c =>
                {
                    var resp = await Call(() => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c), c);
                    return resp.Subscription ?? throw new BillingException(BillingFailure.Upstream, "Billing returned no subscription.");
                }, t, ex => _log.LogWarning(ex, "Cancel of subscription {SubscriptionId} settled against Maxio's record", subscriptionId));

            _log.LogInformation("Subscription {SubscriptionId} of user {UserId} is {State}", subscriptionId, who.UserId, result.State?.Value);
            return ToView(result);
        });

    // ---- helpers ----------------------------------------------------------------------------------------

    private async Task<SubscriptionPlanList> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await Call(() => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + _familyHandle, Page = page, PerPage = PlanPageSize },
                    cancellationToken: ct), ct);
            }
            catch (Exception ex) when (page > 1 && ex is SdkException)
            {
                _log.LogWarning(ex, "Plan list page {Page} failed; returning a partial list", page);
                return new SubscriptionPlanList(plans, false);
            }
            foreach (var p in items.Select(i => i.Product))
            {
                if (p?.Handle == null || p.ArchivedAt != null) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new SubscriptionPlan(p.Handle, p.Name ?? p.Handle, p.Description, cents, cents / 100m, p.Interval, p.IntervalUnit?.Value));
            }
            if (items.Count < PlanPageSize) return new SubscriptionPlanList(plans, true);
        }
        return new SubscriptionPlanList(plans, false);
    }

    private async Task<SubscriptionPlan> RequirePlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(BillingFailure.Invalid, "A plan handle is required.");
        var list = await LoadPlansAsync(ct);
        var plan = list.Plans.FirstOrDefault(p => HandleEquals(p.Handle, planHandle.Trim()));
        if (plan != null) return plan;
        if (!list.IsComplete)
            throw new BillingException(BillingFailure.Upstream, "The plan list could not be read completely; try again.");
        throw new BillingException(BillingFailure.NotFound, $"Plan '{planHandle}' is not offered.");
    }

    private async Task<Customer?> FindCustomerAsync(string userId, CancellationToken ct)
    {
        try
        {
            var resp = await Call(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct), ct);
            var c = resp.Customer;
            return c != null && string.Equals(c.Reference, userId, StringComparison.Ordinal) ? c : null;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(SubscriberIdentity who, CancellationToken ct)
    {
        var customer = await _converge.Once<Customer>($"cust:{who.UserId}",
            find: c => FindCustomerAsync(who.UserId, c),
            write: async c =>
            {
                var local = (who.Email ?? who.UserName).Split('@')[0];
                var resp = await Call(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "eShopOnWeb",
                            Email = who.Email ?? who.UserName,
                            Reference = who.UserId,
                            Organization = who.UserName,
                        },
                    },
                }, cancellationToken: c), c);
                return resp.Customer ?? throw new BillingException(BillingFailure.Upstream, "Billing returned no customer.");
            }, ct);
        return customer.Id ?? throw new BillingException(BillingFailure.Upstream, "Billing returned a customer without an id.");
    }

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await Call(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct), ct);
        return subs.Select(s => s.Subscription)
            .FirstOrDefault(s => s != null && HandleEquals(s.Product?.Handle, planHandle) && InFamily(s) && IsPending(s.State));
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var resp = await Call(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), ct);
            return resp.Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>The subscription must belong to the caller and the configured family; otherwise it "does not exist".</summary>
    private async Task<Subscription> RequireOwnedAsync(SubscriberIdentity who, int id, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(id, ct);
        if (s == null || !string.Equals(s.Customer?.Reference, who.UserId, StringComparison.Ordinal) || !InFamily(s))
            throw new BillingException(BillingFailure.NotFound, "Subscription not found.");
        return s;
    }

    private bool InFamily(Subscription s) => HandleEquals(s.Product?.ProductFamily?.Handle, _familyHandle) && s.Product?.Handle != null;

    private static bool HandleEquals(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsLive(SubscriptionState? s) => s == SubscriptionState.Active || s == SubscriptionState.Trialing;

    /// <summary>States a just-created subscription may transit through; found by a repeat, reported by the state check.</summary>
    private static bool IsPending(SubscriptionState? s) =>
        s != null && s != SubscriptionState.Canceled && s != SubscriptionState.Expired && s != SubscriptionState.FailedToCreate;

    private static SubscriptionView ToView(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0;
        return new SubscriptionView(
            s.Id ?? 0,
            s.Product?.Handle ?? "",
            s.Product?.Name ?? s.Product?.Handle ?? "",
            cents,
            cents / 100m,
            s.Product?.Interval,
            s.Product?.IntervalUnit?.Value,
            s.State?.Value ?? "unknown",
            s.NextAssessmentAt,
            s.CurrentPeriodEndsAt,
            s.CanceledAt);
    }

    private async Task<T> Call<T>(Func<Task<T>> op, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await op().ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// One budget and one error boundary for every operation. Writes run on the budget alone, so a caller that
    /// hangs up cannot cut a write Maxio may already be carrying out; reads also stop when the caller goes.
    /// </summary>
    private async Task<T> Guard<T>(bool write, CancellationToken caller, string name, Func<CancellationToken, Task<T>> op)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(CallBudget);
        var started = DateTime.UtcNow;
        try
        {
            return await op(cts.Token).ConfigureAwait(false);
        }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) when (caller.IsCancellationRequested && !write) { throw; }
        catch (OperationCanceledException ex)
        {
            throw new BillingException(BillingFailure.Timeout, "Billing did not answer in time; the outcome may be unknown, please check your subscriptions.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError(ex, "Maxio {Operation} timed out", name);
            throw new BillingException(BillingFailure.Timeout, "Billing did not answer in time; the outcome may be unknown, please check your subscriptions.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio {Operation} unreachable", name);
            throw new BillingException(BillingFailure.Upstream, "Billing is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials rejected or missing");
            throw new BillingException(BillingFailure.Upstream, "Billing is unavailable.", ex);
        }
        catch (ApiException ex)
        {
            var detail = DetailOf(ex);
            var status = (int)ex.StatusCode;
            _log.Log(status >= 500 ? LogLevel.Error : LogLevel.Warning, ex,
                "Maxio {Operation} failed with HTTP {Status}: {Detail}", name, status, detail);
            if (status == 429) throw new BillingException(BillingFailure.Throttled, "Billing is busy; retry shortly.", ex);
            if (status == 422 || status == 400) throw new BillingException(BillingFailure.Rejected, detail ?? "Billing rejected the request.", ex);
            if (status == 404) throw new BillingException(BillingFailure.NotFound, "Not found.", ex);
            throw new BillingException(BillingFailure.Upstream, "Billing is unavailable.", ex);
        }
        finally
        {
            _log.LogDebug("Maxio {Operation} finished in {Elapsed} ms", name, (DateTime.UtcNow - started).TotalMilliseconds);
        }
    }

    /// <summary>Provider-stated reasons for a refusal (safe to show: they describe the caller's request).</summary>
    private static string? DetailOf(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            default:
                return null;
        }
    }
}
