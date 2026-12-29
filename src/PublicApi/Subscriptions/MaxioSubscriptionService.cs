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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription billing against Maxio Advanced Billing (system of record; nothing is stored locally).
/// Every write is settled against live Maxio state, so a repeat or a dropped call yields the same success.
/// </summary>
public class MaxioSubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private const string ReferencePrefix = "eshoponweb-";

    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    // One send per write: the caller (this class) owns retries via the settling reads.
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(30) };

    // Fixed stripe of in-process gates: serialises one caller's operations without per-user memory.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly string _familyHandle;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _userManager = userManager;
        _logger = logger;
        _familyHandle = settings.Value.ProductFamilyHandle!;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListResult> ListPlansAsync(CancellationToken requestAborted) =>
        Bounded(ct => ListPlansCoreAsync(ct), requestAborted, isWrite: false);

    private async Task<PlanListResult> ListPlansCoreAsync(CancellationToken ct)
    {
        var plans = new List<PlanView>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await Guard(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _familyHandle,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct), nameof(ListPlansCoreAsync));

            foreach (var item in batch)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new PlanView
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (batch.Count == 0) { truncated = false; break; }
        }

        if (truncated)
            _logger.LogWarning("Plan list for family {Family} stopped at the {Max}-page ceiling", _familyHandle, MaxPages);
        return new PlanListResult { Plans = plans, Truncated = truncated };
    }

    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "A plan handle is required.");
        var list = await ListPlansCoreAsync(ct);
        if (list.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (list.Truncated)
            throw new SubscriptionException(HttpStatusCode.BadGateway, "The plan catalog could not be fully read; try again later.");
        throw new SubscriptionException(HttpStatusCode.BadRequest, $"'{planHandle}' is not an available plan.");
    }

    // ------------------------------------------------------------ subscribe

    public Task<SubscriptionOutcome> SubscribeAsync(string username, string planHandle, CancellationToken requestAborted) =>
        Gated(username, requestAborted, isWrite: true, ct => SubscribeCoreAsync(username, planHandle, ct));

    private async Task<SubscriptionOutcome> SubscribeCoreAsync(string username, string planHandle, CancellationToken ct)
    {
        await RequireOfferedPlanAsync(planHandle, ct);
        var customerId = await EnsureCustomerAsync(username, ct);

        var existing = await FindLiveAsync(customerId, planHandle, ct);
        if (existing is not null)
        {
            _logger.LogInformation("Subscribe settled by existing subscription {Id} on {Plan} ({State})", existing.Id, planHandle, existing.State);
            return Outcome(existing, created: false);
        }

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            // No card capture: the shopper is billed by invoice (remittance).
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        },
                    },
                }, WriteOptions, ct);
            var sub = response.Subscription
                ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Maxio returned no subscription.");
            _logger.LogInformation("Subscribed customer {Customer} to {Plan}: subscription {Id} ({State})", customerId, planHandle, sub.Id, sub.State);
            return Outcome(sub, created: true);
        }
        catch (Exception ex) when (ex is not SubscriptionException && !ct.IsCancellationRequested)
        {
            var settled = await TrySettle(() => FindLiveAsync(customerId, planHandle, ct));
            if (settled is not null)
            {
                _logger.LogInformation("Subscribe settled after failure: subscription {Id} on {Plan}", settled.Id, planHandle);
                return Outcome(settled, created: false);
            }
            throw Translate(ex, "CreateSubscription", writeAmbiguous: true);
        }
    }

    // --------------------------------------------------------------- reads

    public Task<IReadOnlyList<SubscriptionView>> ListMineAsync(string username, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var customerId = await FindCustomerIdAsync(username, ct);
            if (customerId is null) return (IReadOnlyList<SubscriptionView>)Array.Empty<SubscriptionView>();
            var subs = await ListSubscriptionsAsync(customerId.Value, ct);
            return subs.Select(ToView).ToList();
        }, requestAborted, isWrite: false);

    // --------------------------------------------------------------- switch

    public Task<SubscriptionOutcome> SwitchAsync(string username, int subscriptionId, string newPlanHandle, CancellationToken requestAborted) =>
        Gated(username, requestAborted, isWrite: true, ct => SwitchCoreAsync(username, subscriptionId, newPlanHandle, ct));

    private async Task<SubscriptionOutcome> SwitchCoreAsync(string username, int subscriptionId, string newPlanHandle, CancellationToken ct)
    {
        await RequireOfferedPlanAsync(newPlanHandle, ct);
        var current = await RequireOwnedAsync(username, subscriptionId, ct);

        if (HasPlan(current, newPlanHandle) && IsLive(current))
            return Outcome(current, created: false);
        if (!IsLive(current))
            throw new SubscriptionException(HttpStatusCode.Conflict, "This subscription is no longer active and cannot be switched.");

        try
        {
            var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = newPlanHandle },
                    },
                }, WriteOptions, ct);
            var sub = response.Subscription
                ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Maxio returned no subscription.");
            _logger.LogInformation("Switched subscription {Id} to {Plan}", subscriptionId, newPlanHandle);
            return Outcome(sub, created: true);
        }
        catch (Exception ex) when (ex is not SubscriptionException && !ct.IsCancellationRequested)
        {
            var settled = await TrySettle(async () =>
            {
                var s = await ReadSubscriptionAsync(subscriptionId, ct);
                return s is not null && HasPlan(s, newPlanHandle) ? s : null;
            });
            if (settled is not null)
            {
                _logger.LogInformation("Switch settled after failure: subscription {Id} is on {Plan}", subscriptionId, newPlanHandle);
                return Outcome(settled, created: false);
            }
            throw Translate(ex, "MigrateSubscriptionProduct", writeAmbiguous: true);
        }
    }

    // --------------------------------------------------------------- cancel

    public Task<SubscriptionOutcome> CancelAsync(string username, int subscriptionId, CancellationToken requestAborted) =>
        Gated(username, requestAborted, isWrite: true, ct => CancelCoreAsync(username, subscriptionId, ct));

    private async Task<SubscriptionOutcome> CancelCoreAsync(string username, int subscriptionId, CancellationToken ct)
    {
        var current = await RequireOwnedAsync(username, subscriptionId, ct);
        if (IsEnded(current))
            return Outcome(current, created: false);

        try
        {
            // No body: cancels immediately (never cancel-at-end-of-period, which leaves it active).
            var response = await _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, WriteOptions, ct);
            var sub = response.Subscription
                ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Maxio returned no subscription.");
            _logger.LogInformation("Canceled subscription {Id} ({State})", subscriptionId, sub.State);
            return Outcome(sub, created: true);
        }
        catch (Exception ex) when (ex is not SubscriptionException && !ct.IsCancellationRequested)
        {
            var settled = await TrySettle(async () =>
            {
                var s = await ReadSubscriptionAsync(subscriptionId, ct);
                return s is not null && IsEnded(s) ? s : null;
            });
            if (settled is not null)
            {
                _logger.LogInformation("Cancel settled after failure: subscription {Id} is {State}", subscriptionId, settled.State);
                return Outcome(settled, created: false);
            }
            throw Translate(ex, "CancelSubscription", writeAmbiguous: true);
        }
    }

    // ------------------------------------------------------------ customers

    private static string ReferenceFor(string username) => ReferencePrefix + username;

    /// <summary>Looks the caller's customer up by reference. A genuine 404 is the only "absent" answer.</summary>
    private async Task<int?> FindCustomerIdAsync(string username, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = ReferenceFor(username) }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not SubscriptionException && !ct.IsCancellationRequested)
        {
            throw Translate(ex, "ReadCustomerByReference", writeAmbiguous: false);
        }
    }

    private async Task<int> EnsureCustomerAsync(string username, CancellationToken ct)
    {
        var found = await FindCustomerIdAsync(username, ct);
        if (found is not null) return found.Value;

        var user = await _userManager.FindByNameAsync(username)
            ?? throw new SubscriptionException(HttpStatusCode.Unauthorized, "Unknown user.");
        var email = string.IsNullOrWhiteSpace(user.Email) ? username : user.Email;
        var local = email.Split('@')[0];

        try
        {
            var r = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = ReferenceFor(username),
                        },
                    },
                }, WriteOptions, ct);
            var id = r.Customer.Id ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Maxio returned no customer id.");
            _logger.LogInformation("Created Maxio customer {Id}", id);
            return id;
        }
        catch (Exception ex) when (ex is not SubscriptionException && !ct.IsCancellationRequested)
        {
            var settled = await TrySettle(async () => (await FindCustomerIdAsync(username, ct)) is { } cid ? (object)cid : null);
            if (settled is int sid) return sid;
            throw Translate(ex, "CreateCustomer", writeAmbiguous: true);
        }
    }

    // -------------------------------------------------------- subscriptions

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await Guard(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct), "ListCustomerSubscriptions");
        return list.Select(s => s.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription?> FindLiveAsync(int customerId, string planHandle, CancellationToken ct) =>
        (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => HasPlan(s, planHandle) && IsLive(s));

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not SubscriptionException && !ct.IsCancellationRequested)
        {
            throw Translate(ex, "ReadSubscription", writeAmbiguous: false);
        }
    }

    /// <summary>Loads the subscription and proves it belongs to the caller; otherwise it is "not found".</summary>
    private async Task<Subscription> RequireOwnedAsync(string username, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
        var customerId = await FindCustomerIdAsync(username, ct) ?? throw notFound;
        var sub = await ReadSubscriptionAsync(subscriptionId, ct) ?? throw notFound;
        if (sub.Customer?.Id != customerId) throw notFound;
        return sub;
    }

    private static bool HasPlan(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static bool IsLive(Subscription s) =>
        s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing
        || s.State == SubscriptionState.Pending || s.State == SubscriptionState.Assessing
        || s.State == SubscriptionState.AwaitingSignup;

    private static bool IsEnded(Subscription s) =>
        s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired;

    private static bool IsActive(Subscription s) =>
        s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static SubscriptionOutcome Outcome(Subscription s, bool created) =>
        new() { Subscription = ToView(s), Created = created };

    private static SubscriptionView ToView(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        State = s.State?.Value,
        IsActive = IsActive(s),
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    // ------------------------------------------------------------- plumbing

    private async Task<T> Gated<T>(string username, CancellationToken requestAborted, bool isWrite, Func<CancellationToken, Task<T>> work)
    {
        var gate = Gates[(uint)StringComparer.Ordinal.GetHashCode(username) % (uint)Gates.Length];
        await gate.WaitAsync(requestAborted);
        try
        {
            return await Bounded(work, requestAborted, isWrite);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The one total bound: a read also stops when the HTTP client disconnects; a write runs on the
    /// budget alone so a hang-up never cuts it after Maxio may have acted.
    /// </summary>
    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken requestAborted, bool isWrite)
    {
        using var cts = isWrite
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "The billing system did not answer in time.");
        }
    }

    /// <summary>Re-reads (bounded tries) after a failed write; null means "nothing found", never "unreadable".</summary>
    private async Task<T?> TrySettle<T>(Func<Task<T?>> read) where T : class
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try { return await read(); }
            catch (Exception ex) when (ex is SubscriptionException or SdkException)
            {
                _logger.LogWarning("Settling read failed (attempt {Attempt}): {Type}", attempt + 1, ex.GetType().Name);
            }
        }
        return null;
    }

    private async Task<T> Guard<T>(Func<Task<T>> call, string operation)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex, operation, writeAmbiguous: false);
        }
    }

    /// <summary>The single failure ladder: one mapping from SDK failure kind to caller-facing status.</summary>
    private SubscriptionException Translate(Exception ex, string operation, bool writeAmbiguous)
    {
        switch (ex)
        {
            case SubscriptionException se:
                return se;

            case ApiException<CreateSubscriptionError> a:
                return Refused(a, operation, a.Error.Match(
                    onErrorListResponseModel: e => string.Join("; ", e.Errors),
                    otherwise: _ => null));

            case ApiException<MigrateSubscriptionProductError> a:
                return Refused(a, operation, a.Error.Match(
                    onErrorListResponseModel: e => string.Join("; ", e.Errors),
                    otherwise: _ => null));

            case ApiException<CreateCustomerError> a:
                return Refused(a, operation, null);

            case ApiException<CancelSubscriptionError> a:
                return Refused(a, operation, null);

            case ApiException<ListProductsForProductFamilyError> a:
                return Refused(a, operation, null);

            case ApiException<RawError> a:
                return Refused(a, operation, null);

            case ApiException a: // includes ResponseDeserializationException
                _logger.LogError("Maxio {Op}: unreadable response (HTTP {Status})", operation, (int)a.StatusCode);
                return new SubscriptionException(HttpStatusCode.BadGateway,
                    writeAmbiguous ? "The outcome is unknown; check your subscriptions." : "The billing system returned an unreadable response.", ex);

            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogError("Maxio {Op}: no usable response ({Type})", operation, ex.GetType().Name);
                return new SubscriptionException(HttpStatusCode.BadGateway,
                    writeAmbiguous ? "The outcome is unknown; check your subscriptions." : "The billing system is unreachable.", ex);

            case AuthSchemeException:
                _logger.LogError("Maxio {Op}: credentials missing or rejected", operation);
                return new SubscriptionException(HttpStatusCode.BadGateway, "The billing system is unavailable.", ex);

            default:
                _logger.LogError(ex, "Maxio {Op}: unexpected failure", operation);
                return new SubscriptionException(HttpStatusCode.InternalServerError, "Unexpected error.", ex);
        }
    }

    private SubscriptionException Refused(ApiException ex, string operation, string? detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio {Op} refused: HTTP {Status} {Detail}", operation, status, detail);
        // Our own credentials / quota or a provider fault is not the caller's problem.
        if (status is 401 or 403 or 429 or >= 500)
            return new SubscriptionException(HttpStatusCode.BadGateway, "The billing system is unavailable.", ex);
        if (status == 404)
            return new SubscriptionException(HttpStatusCode.NotFound, "Not found.", ex);
        if (status == 422)
            return new SubscriptionException(HttpStatusCode.UnprocessableEntity, detail ?? "The billing system rejected the request.", ex);
        return new SubscriptionException(HttpStatusCode.BadGateway, "The billing system rejected the request.", ex);
    }
}
