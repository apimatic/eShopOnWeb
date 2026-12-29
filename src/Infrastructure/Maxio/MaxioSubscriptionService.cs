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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing backed subscriptions. Maxio is the system of record: nothing is persisted locally.
/// A Maxio customer is located by <c>reference</c> = the eShopOnWeb user name.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    // Writes are sent exactly once: the SDK must never resend them.
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(15) };

    private static readonly HashSet<string> LiveStates = new[]
    {
        SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.Assessing, SubscriptionState.PastDue,
        SubscriptionState.SoftFailure, SubscriptionState.Unpaid, SubscriptionState.Paused, SubscriptionState.OnHold,
        SubscriptionState.Pending, SubscriptionState.AwaitingSignup
    }.Select(s => s.Value).ToHashSet();

    private static readonly HashSet<string> MigratableStates =
        new HashSet<string> { SubscriptionState.Active.Value, SubscriptionState.Trialing.Value };

    private const int PageSize = 200;
    private const int MaxPlanPages = 25;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(45);

    // Fixed stripe of locks (not per-user state): serialises same-user ensure-customer/subscribe on one instance.
    // Across instances the settle reads decide.
    private static readonly SemaphoreSlim[] Stripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _familyHandle;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _familyHandle = settings.Value.ProductFamilyHandle!;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListing> ListPlansAsync(CancellationToken ct) =>
        Guard(ReadBudget, ct, linkCaller: true, c => LoadPlansAsync(c));

    private async Task<PlanListing> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var complete = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _familyHandle,
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt != null) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new SubscriptionPlan(p.Handle, p.Name ?? p.Handle, p.Description, cents, cents / 100m,
                    p.Interval, p.IntervalUnit?.Value));
            }

            if (items.Count < PageSize) { complete = true; break; }
        }

        if (!complete)
            _logger.LogWarning("Plan listing stopped at the {Max}-page ceiling; result is partial", MaxPlanPages);
        return new PlanListing(plans, complete);
    }

    private async Task<SubscriptionPlan> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(SubscriptionFailure.InvalidRequest, "A plan handle is required.");
        var listing = await LoadPlansAsync(ct);
        var plan = listing.Plans.FirstOrDefault(p => p.Handle == handle);
        if (plan != null) return plan;
        if (!listing.IsComplete)
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The plan catalog could not be fully read.");
        throw new SubscriptionException(SubscriptionFailure.InvalidRequest, $"Unknown plan '{handle}'.");
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionInfo> SubscribeAsync(SubscriberIdentity user, string planHandle, CancellationToken ct) =>
        // A write: runs on the budget alone so a client hang-up never cuts it after Maxio may have acted.
        Guard(SubscribeBudget, ct, linkCaller: false, async c =>
        {
            await RequirePlanAsync(planHandle, c);

            var stripe = Stripes[(uint)StringComparer.Ordinal.GetHashCode(user.UserName) % (uint)Stripes.Length];
            await stripe.WaitAsync(c);
            try
            {
                var customerId = await EnsureCustomerAsync(user, c);

                var existing = await FindAsync(customerId, s => IsLive(s) && s.Product?.Handle == planHandle, c);
                if (existing != null) return ToInfo(existing);

                try
                {
                    var created = await _client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    // Plans do not require a payment method, so collect by invoice/remittance
                                    // rather than an automatic card charge that has no card to charge.
                                    PaymentCollectionMethod = CollectionMethod.Remittance
                                }
                            }
                        }, WriteOptions, c);

                    var sub = created.Subscription
                              ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing returned no subscription.");
                    if (!IsLive(sub))
                    {
                        _logger.LogError("Subscribe produced non-live state {State}", sub.State?.Value);
                        throw new SubscriptionException(SubscriptionFailure.Upstream,
                            "The subscription could not be activated.");
                    }
                    _logger.LogInformation("Subscribed {User} to {Plan}: subscription {Id}", user.UserName, planHandle, sub.Id);
                    return ToInfo(sub);
                }
                catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
                {
                    // Settle: did the write land (dropped call, repeat, refusal saying it exists)?
                    var landed = await TrySettleAsync(() => FindAsync(customerId,
                        s => IsLive(s) && s.Product?.Handle == planHandle, c));
                    if (landed != null)
                    {
                        _logger.LogWarning("Subscribe outcome settled by read for {User}/{Plan}", user.UserName, planHandle);
                        return ToInfo(landed);
                    }
                    throw Translate(ex, "subscribe");
                }
            }
            finally { stripe.Release(); }
        });

    private async Task<int> EnsureCustomerAsync(SubscriberIdentity user, CancellationToken ct)
    {
        var found = await ReadCustomerAsync(user.UserName, ct);
        if (found != null) return found.Value;

        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email!
            : user.UserName.Contains('@') ? user.UserName : $"{Uri.EscapeDataString(user.UserName)}@users.eshoponweb.invalid";
        var local = (user.UserName.Contains('@') ? user.UserName[..user.UserName.IndexOf('@')] : user.UserName);
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "eShopOnWeb",
                            Email = email,
                            Reference = user.UserName
                        }
                    }
                }, WriteOptions, ct);
            return created.Customer.Id
                   ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing returned no customer id.");
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            var again = await TrySettleAsync(() => ReadCustomerAsync(user.UserName, ct));
            if (again != null) return again.Value;
            throw Translate(ex, "create customer");
        }
    }

    /// <returns>customer id, or null when no customer carries this reference.</returns>
    private async Task<int?> ReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "read customer");
        }
    }

    // ---------------------------------------------------------------- reads

    public Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(SubscriberIdentity user, CancellationToken ct) =>
        Guard(ReadBudget, ct, linkCaller: true, async c =>
        {
            var customerId = await ReadCustomerAsync(user.UserName, c);
            if (customerId == null) return (IReadOnlyList<SubscriptionInfo>)Array.Empty<SubscriptionInfo>();
            var subs = await ListRawAsync(customerId.Value, c);
            // Only this family: a customer may hold other products on the site.
            var plans = (await LoadPlansAsync(c)).Plans.Select(p => p.Handle).ToHashSet();
            return subs.Where(s => s.Product?.ProductFamily?.Handle is { } fh
                                       ? fh == _familyHandle
                                       : s.Product?.Handle is { } h && plans.Contains(h))
                .Select(ToInfo).ToList();
        });

    private async Task<IReadOnlyList<Subscription>> ListRawAsync(int customerId, CancellationToken ct)
    {
        try
        {
            var list = await _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);
            return list.Select(x => x.Subscription).Where(s => s != null).Select(s => s!).ToList();
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "list subscriptions");
        }
    }

    private async Task<Subscription?> FindAsync(int customerId, Func<Subscription, bool> match, CancellationToken ct) =>
        (await ListRawAsync(customerId, ct)).FirstOrDefault(match);

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionInfo> SwitchPlanAsync(SubscriberIdentity user, int subscriptionId, string newPlanHandle,
        CancellationToken ct) =>
        Guard(SubscribeBudget, ct, linkCaller: false, async c =>
        {
            await RequirePlanAsync(newPlanHandle, c);
            var (customerId, current) = await RequireOwnedAsync(user, subscriptionId, c);

            if (current.Product?.Handle == newPlanHandle) return ToInfo(current);   // already there
            if (current.State == null || !MigratableStates.Contains(current.State.Value))
                throw new SubscriptionException(SubscriptionFailure.Rejected,
                    $"A subscription in state '{current.State?.Value}' cannot change plan.");

            try
            {
                var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = newPlanHandle }
                        }
                    }, WriteOptions, c);
                var sub = migrated.Subscription
                          ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing returned no subscription.");
                _logger.LogInformation("Switched subscription {Id} to {Plan}", subscriptionId, newPlanHandle);
                return ToInfo(sub);
            }
            catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
            {
                var landed = await TrySettleAsync(() => FindAsync(customerId,
                    s => s.Id == subscriptionId && s.Product?.Handle == newPlanHandle, c));
                if (landed != null)
                {
                    _logger.LogWarning("Switch outcome settled by read for subscription {Id}", subscriptionId);
                    return ToInfo(landed);
                }
                throw Translate(ex, "switch plan");
            }
        });

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionInfo> CancelAsync(SubscriberIdentity user, int subscriptionId, CancellationToken ct) =>
        Guard(SubscribeBudget, ct, linkCaller: false, async c =>
        {
            var (customerId, current) = await RequireOwnedAsync(user, subscriptionId, c);
            if (current.State == SubscriptionState.Canceled) return ToInfo(current);   // already canceled

            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId
                    }, WriteOptions, c);
                var sub = canceled.Subscription
                          ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing returned no subscription.");
                _logger.LogInformation("Canceled subscription {Id}", subscriptionId);
                return ToInfo(sub);
            }
            catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
            {
                var landed = await TrySettleAsync(() => FindAsync(customerId,
                    s => s.Id == subscriptionId && s.State == SubscriptionState.Canceled, c));
                if (landed != null)
                {
                    _logger.LogWarning("Cancel outcome settled by read for subscription {Id}", subscriptionId);
                    return ToInfo(landed);
                }
                throw Translate(ex, "cancel");
            }
        });

    // ---------------------------------------------------------------- helpers

    /// <summary>Ownership check: the id must be in the list of the caller's own Maxio customer, else 404.</summary>
    private async Task<(int CustomerId, Subscription Sub)> RequireOwnedAsync(SubscriberIdentity user, int subscriptionId,
        CancellationToken ct)
    {
        var customerId = await ReadCustomerAsync(user.UserName, ct);
        var sub = customerId == null ? null : await FindAsync(customerId.Value, s => s.Id == subscriptionId, ct);
        if (sub == null)
            throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
        return (customerId!.Value, sub);
    }

    private static bool IsLive(Subscription s) => s.State != null && LiveStates.Contains(s.State.Value);

    private static SubscriptionInfo ToInfo(Subscription s)
    {
        var cents = s.Product?.PriceInCents ?? s.ProductPriceInCents;
        return new SubscriptionInfo(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, cents, cents / 100m,
            s.State?.Value ?? "unknown", s.NextAssessmentAt ?? s.CurrentPeriodEndsAt, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    /// <summary>Total bound for a whole operation. A write does not follow the caller's abort token.</summary>
    private async Task<T> Guard<T>(TimeSpan budget, CancellationToken caller, bool linkCaller,
        Func<CancellationToken, Task<T>> body)
    {
        using var cts = linkCaller ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
        cts.CancelAfter(budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !(linkCaller && caller.IsCancellationRequested))
        {
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The billing system did not answer in time.");
        }
    }

    /// <summary>Settle read after an ambiguous write; its own short budget, never the (possibly spent) call token.</summary>
    private async Task<T?> TrySettleAsync<T>(Func<Task<T?>> read) where T : class?
    {
        try { return await read(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Settle read failed"); return null; }
    }

    private async Task<int?> TrySettleAsync(Func<Task<int?>> read)
    {
        try { return await read(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Settle read failed"); return null; }
    }

    private SubscriptionException Translate(Exception ex, string op)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e:
                return FromApi(e, op, e.Error.TryGetErrorListResponseModel(out var m1) ? Join(m1) : null);
            case ApiException<CreateCustomerError> e:
                return FromApi(e, op, e.Error.TryGetCustomerErrorResponseModel(out _)
                    ? "The customer details were rejected." : null);
            case ApiException<MigrateSubscriptionProductError> e:
                return FromApi(e, op, e.Error.TryGetErrorListResponseModel(out var m3) ? Join(m3) : null);
            case ApiException<CancelSubscriptionError> e:
                return FromApi(e, op, e.Error.TryGetCancelSubscriptionErrorResponse(out var m4)
                    ? (m4.TryGetErrorListResponseModel(out var l) ? Join(l) : null) : null);
            case ApiException e:   // Case B ApiException<RawError>, ResponseDeserializationException, ...
                return FromApi(e, op, null);
            case SdkTimeoutException e:
                _logger.LogError(e, "Maxio timeout during {Op}", op);
                return new SubscriptionException(SubscriptionFailure.Timeout, "The billing system did not answer in time.", e);
            case SdkConnectionException e:
                _logger.LogError(e, "Maxio unreachable during {Op}", op);
                return new SubscriptionException(SubscriptionFailure.Upstream, "The billing system is unreachable.", e);
            case AuthSchemeException e:
                _logger.LogError(e, "Maxio credentials unusable during {Op}", op);
                return new SubscriptionException(SubscriptionFailure.Upstream, "The billing system is unavailable.", e);
            default:
                _logger.LogError(ex, "Unexpected failure during {Op}", op);
                return new SubscriptionException(SubscriptionFailure.Upstream, "The billing system is unavailable.", ex);
        }

        static string Join(ErrorListResponseModel m) => string.Join("; ", m.Errors);
    }

    private SubscriptionException FromApi(ApiException ex, string op, string? detail)
    {
        var code = (int)ex.StatusCode;
        _logger.LogWarning("Maxio {Op} answered HTTP {Status}: {Detail}", op, code, detail);
        // 401/403/429 concern OUR credentials/quota, not the caller's request.
        if (code is 401 or 403 or 429 || code >= 500 || ex is ResponseDeserializationException && code < 300 )
            return new SubscriptionException(SubscriptionFailure.Upstream, "The billing system is unavailable.", ex);
        if (code == 404)
            return new SubscriptionException(SubscriptionFailure.NotFound, "Not found in the billing system.", ex);
        return new SubscriptionException(SubscriptionFailure.Rejected,
            detail ?? "The billing system rejected the request.", ex);
    }
}
