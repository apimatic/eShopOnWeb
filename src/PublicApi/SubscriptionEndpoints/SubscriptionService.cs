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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record PlanDto(string Handle, string Name, string? Description, decimal Price, int? Interval, string? IntervalUnit);

public record PlanListResult(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int SubscriptionId,
    string State,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

/// <summary>A failure presented to the API caller: carries the HTTP status to answer with and a caller-safe message.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

public interface ISubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string userName, string subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, string subscriptionId, CancellationToken ct);
}

public class SubscriptionService : ISubscriptionService
{
    private const int PLANS_PER_PAGE = 200;
    private const int MAX_PLAN_PAGES = 20;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(120);

    // States that mean the subscription no longer counts as something the user holds.
    private static readonly HashSet<string> NotLiveStates = new()
    {
        "canceled", "expired", "trial_ended", "unpaid", "failed_to_create"
    };

    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(60) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public operations

    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) =>
        Bounded(ReadBudget, ct, c => GetPlansAsync(c));

    public Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName, CancellationToken ct) =>
        Bounded<IReadOnlyList<SubscriptionDto>>(ReadBudget, ct, async c =>
        {
            var customerId = await FindCustomerIdAsync(userName, c);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var subs = await ListCustomerSubscriptionsAsync(customerId.Value, c);
            return subs.Select(ToDto).ToList();
        });

    /// <summary>Write path: callers must pass a token that is NOT the HTTP abort token (a hang-up never cuts a write).</summary>
    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Bounded(WriteBudget, ct, async c =>
        {
            await RequirePlanAsync(planHandle, c);
            var customerId = await EnsureCustomerAsync(userName, c);

            // Repeat: the user already holds this plan -> that is the answer for every caller.
            var existing = FindLiveOnPlan(await ListCustomerSubscriptionsAsync(customerId, c), planHandle);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe is a repeat; customer {CustomerId} already holds subscription {SubscriptionId}", customerId, existing.Id);
                return ToDto(existing);
            }

            Subscription created;
            try
            {
                created = await CallAsync("CreateSubscription", async () =>
                    (await _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // No card capture: Maxio invoices the customer and payment is recorded out of band.
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                            }
                        }
                    }, WriteOptions, c)).Subscription ?? throw new InvalidOperationException("Maxio returned no subscription."),
                    DetailOf<CreateSubscriptionError>);
            }
            catch (MaxioCallException ex)
            {
                // Refused or the connection dropped: the call may still have been carried out. Look again.
                var held = await TryFindAsync(customerId, planHandle, c);
                if (held is not null)
                {
                    _logger.LogWarning("CreateSubscription failed ({Status}) but customer {CustomerId} holds subscription {SubscriptionId}; treating as success", ex.Status, customerId, held.Id);
                    return ToDto(held);
                }
                throw Translate(ex);
            }

            // Simultaneous double submit: both racers may have passed the check above. Converge on the lowest id.
            try
            {
                var live = LiveOnPlan(await ListCustomerSubscriptionsAsync(customerId, c), planHandle).ToList();
                var lowest = live.Where(s => s.Id.HasValue).OrderBy(s => s.Id).FirstOrDefault();
                if (lowest is not null && created.Id.HasValue && lowest.Id != created.Id && live.Count > 1)
                {
                    _logger.LogWarning("Duplicate subscribe race: cancelling {SubscriptionId}, keeping {KeptId}", created.Id, lowest.Id);
                    try { await CancelCoreAsync(created.Id.Value, c); }
                    catch (MaxioCallException cex) { _logger.LogWarning("Could not cancel duplicate {SubscriptionId} ({Status})", created.Id, cex.Status); }
                    return ToDto(lowest);
                }
            }
            catch (MaxioCallException) { /* the subscription exists; the confirmation below stands */ }

            _logger.LogInformation("Customer {CustomerId} subscribed: subscription {SubscriptionId}", customerId, created.Id);
            return ToDto(created);
        });

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, string subscriptionId, string planHandle, CancellationToken ct) =>
        Bounded(WriteBudget, ct, async c =>
        {
            var id = ParseId(subscriptionId);
            await RequirePlanAsync(planHandle, c);
            var current = await RequireOwnedAsync(userName, id, c);

            if (IsLive(current) && string.Equals(current.Product?.Handle, planHandle, StringComparison.Ordinal))
                return ToDto(current); // already on that plan: a repeat

            try
            {
                var migrated = await CallAsync("MigrateSubscriptionProduct", async () =>
                    (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, WriteOptions, c)).Subscription ?? throw new InvalidOperationException("Maxio returned no subscription."),
                    DetailOf<MigrateSubscriptionProductError>);
                _logger.LogInformation("Subscription {SubscriptionId} switched plan", id);
                return ToDto(migrated);
            }
            catch (MaxioCallException ex)
            {
                var now = await TryReadAsync(id, c);
                if (now is not null && IsLive(now) && string.Equals(now.Product?.Handle, planHandle, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Switch of {SubscriptionId} failed ({Status}) but it is on the requested plan; treating as success", id, ex.Status);
                    return ToDto(now);
                }
                throw Translate(ex);
            }
        });

    public Task<SubscriptionDto> CancelAsync(string userName, string subscriptionId, CancellationToken ct) =>
        Bounded(WriteBudget, ct, async c =>
        {
            var id = ParseId(subscriptionId);
            var current = await RequireOwnedAsync(userName, id, c);
            if (IsState(current, "canceled")) return ToDto(current); // already cancelled: a repeat

            try
            {
                var cancelled = await CancelCoreAsync(id, c);
                _logger.LogInformation("Subscription {SubscriptionId} cancelled", id);
                return ToDto(cancelled);
            }
            catch (MaxioCallException ex)
            {
                var now = await TryReadAsync(id, c);
                if (now is not null && IsState(now, "canceled"))
                {
                    _logger.LogWarning("Cancel of {SubscriptionId} failed ({Status}) but it is cancelled; treating as success", id, ex.Status);
                    return ToDto(now);
                }
                throw Translate(ex);
            }
        });

    // ---------------------------------------------------------------- building blocks

    private Task<Subscription> CancelCoreAsync(int id, CancellationToken ct) =>
        CallAsync("CancelSubscription", async () =>
            (await _client.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
            {
                SubscriptionId = id
            }, WriteOptions, ct)).Subscription ?? throw new InvalidOperationException("Maxio returned no subscription."),
            null);

    /// <summary>Reads every product of the configured family (the set of plans this app offers).</summary>
    private async Task<(List<Product> Products, bool Truncated)> ReadProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PLAN_PAGES; page++)
        {
            var p = page;
            var items = await CallAsync("ListProductsForProductFamily", () =>
                _client.ProductFamilies.ListProductsForProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = p,
                    PerPage = PLANS_PER_PAGE
                }, null, ct), null);
            all.AddRange(items.Select(i => i.Product).Where(x => x is not null && x.ArchivedAt is null)!);
            if (items.Count < PLANS_PER_PAGE) return (all, false);
        }
        return (all, true); // cap reached: the list may be cut short
    }

    private async Task<PlanListResult> GetPlansAsync(CancellationToken ct)
    {
        var (products, truncated) = await ReadProductsAsync(ct);
        var plans = products
            .Where(p => !string.IsNullOrEmpty(p.Handle))
            .Select(p => new PlanDto(p.Handle!, p.Name ?? p.Handle!, p.Description,
                (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value))
            .ToList();
        return new PlanListResult(plans, truncated);
    }

    /// <summary>The plan handle must be one the plans listing offers for the configured family.</summary>
    private async Task RequirePlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var result = await GetPlansAsync(ct);
        if (result.Plans.Any(p => p.Handle == planHandle)) return;
        if (result.Truncated)
            throw new SubscriptionException(503, "The plan list could not be read completely; try again later.");
        throw new SubscriptionException(400, $"'{planHandle}' is not an available plan.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await CallAsync("ReadCustomerByReference", () =>
                _client.Customers.ReadCustomerByReference(new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest
                {
                    Reference = reference
                }, null, ct), null);
            return r.Customer?.Id;
        }
        catch (MaxioCallException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null; // only a 404 means "no such customer"; any other failure is an error, not an absence
        }
        catch (MaxioCallException ex)
        {
            throw Translate(ex);
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(userName, ct);
        if (existing is not null) return existing.Value;

        var user = await _userManager.FindByNameAsync(userName);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : userName;
        var at = email.IndexOf('@');
        var first = at > 0 ? email[..at] : email;
        try
        {
            var created = await CallAsync("CreateCustomer", () =>
                _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = userName }
                    }
                }, WriteOptions, ct), null);
            var id = created.Customer?.Id;
            if (id is not null) return id.Value;
            throw new SubscriptionException(502, "The billing system returned an unexpected response.");
        }
        catch (MaxioCallException ex)
        {
            // Refused (e.g. duplicate reference from a parallel request) or dropped: the customer may exist now.
            var again = await FindCustomerIdAsync(userName, ct);
            if (again is not null) return again.Value;
            throw Translate(ex);
        }
    }

    private async Task<List<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        try
        {
            var items = await CallAsync("ListCustomerSubscriptions", () =>
                _client.Customers.ListCustomerSubscriptions(new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest
                {
                    CustomerId = customerId
                }, null, ct), null);
            return items.Select(i => i.Subscription).Where(s => s is not null).ToList()!;
        }
        catch (MaxioCallException ex)
        {
            throw Translate(ex);
        }
    }

    private async Task<Subscription> RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(userName, ct);
        if (customerId is null) throw new SubscriptionException(404, "Subscription not found.");
        var subs = await ListCustomerSubscriptionsAsync(customerId.Value, ct);
        return subs.FirstOrDefault(s => s.Id == subscriptionId)
               ?? throw new SubscriptionException(404, "Subscription not found.");
    }

    private async Task<Subscription?> TryFindAsync(int customerId, string planHandle, CancellationToken ct)
    {
        try { return FindLiveOnPlan(await ListCustomerSubscriptionsAsync(customerId, ct), planHandle); }
        catch (SubscriptionException) { return null; }
    }

    private async Task<Subscription?> TryReadAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await CallAsync("ReadSubscription", () =>
                _client.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest
                {
                    SubscriptionId = id
                }, null, ct), null);
            return r.Subscription;
        }
        catch (MaxioCallException) { return null; }
    }

    // ---------------------------------------------------------------- helpers

    private static int ParseId(string subscriptionId) =>
        int.TryParse(subscriptionId, out var id) && id > 0
            ? id
            : throw new SubscriptionException(400, "subscriptionId must be a number.");

    private static bool IsState(Subscription s, string wire) => s.State?.Value == wire;
    private static bool IsLive(Subscription s) => s.State is not null && !NotLiveStates.Contains(s.State.Value);

    private static IEnumerable<Subscription> LiveOnPlan(IEnumerable<Subscription> subs, string handle) =>
        subs.Where(s => IsLive(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal));

    private static Subscription? FindLiveOnPlan(IEnumerable<Subscription> subs, string handle) =>
        LiveOnPlan(subs, handle).OrderBy(s => s.Id).FirstOrDefault();

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents;
        return new SubscriptionDto(
            s.Id ?? 0,
            s.State?.Value ?? "unknown",
            s.Product?.Handle,
            s.Product?.Name,
            cents.HasValue ? cents.Value / 100m : null,
            s.NextAssessmentAt,
            s.CurrentPeriodEndsAt,
            s.CanceledAt);
    }

    private static string? DetailOf<TError>(ApiException ex) where TError : ApiError =>
        ex is ApiException<TError> typed && typed.Error is CreateSubscriptionError cse && cse.TryGetErrorListResponseModel(out var m1) ? string.Join("; ", m1.Errors)
        : ex is ApiException<TError> typed2 && typed2.Error is MigrateSubscriptionProductError mse && mse.TryGetErrorListResponseModel(out var m2) ? string.Join("; ", m2.Errors)
        : null;

    private async Task<T> Bounded<T>(TimeSpan budget, CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing system did not answer in time.");
        }
    }

    /// <summary>Runs one SDK call and converts every SDK failure into a <see cref="MaxioCallException"/>.</summary>
    private async Task<T> CallAsync<T>(string operation, Func<Task<T>> call, Func<ApiException, string?>? detail)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex) // ApiException<TError> and ResponseDeserializationException
        {
            var ok2xx = (int)ex.StatusCode is >= 200 and < 300;
            var msg = detail?.Invoke(ex);
            if (msg is null && ex is ApiException<RawError> raw) msg = null; // raw bodies are not echoed to callers
            _logger.LogWarning("Maxio {Operation} answered {Status}{Detail}", operation, (int)ex.StatusCode, msg is null ? "" : ": " + msg);
            throw new MaxioCallException(operation, ex.StatusCode, unknownOutcome: ok2xx, msg, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException: the outcome of a write is unknown
        {
            _logger.LogWarning("Maxio {Operation} got no usable response ({Type})", operation, ex.GetType().Name);
            throw new MaxioCallException(operation, null, unknownOutcome: true, null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} could not authenticate (credentials missing or unusable)", operation);
            throw new MaxioCallException(operation, null, unknownOutcome: false, null, ex);
        }
    }

    /// <summary>Maps a provider failure to the status the caller sees. Our own credentials/quota are never the caller's fault.</summary>
    private static SubscriptionException Translate(MaxioCallException ex)
    {
        var s = (int?)ex.Status;
        return s switch
        {
            404 => new SubscriptionException(404, "Not found.", ex),
            400 or 409 or 422 => new SubscriptionException(422,
                ex.Detail is null ? "The billing system rejected the request." : "The billing system rejected the request: " + ex.Detail, ex),
            429 => new SubscriptionException(503, "The billing system is temporarily unavailable.", ex),
            _ => new SubscriptionException(502, ex.UnknownOutcome
                ? "The billing system did not confirm the result; check your subscriptions before retrying."
                : "The billing system is unavailable.", ex),
        };
    }
}

/// <summary>An SDK failure, reduced to what the service needs to reconcile and translate it.</summary>
public class MaxioCallException : Exception
{
    public string Operation { get; }
    public HttpStatusCode? Status { get; }
    public bool UnknownOutcome { get; }
    public string? Detail { get; }

    public MaxioCallException(string operation, HttpStatusCode? status, bool unknownOutcome, string? detail, Exception inner)
        : base($"Maxio {operation} failed", inner)
    {
        Operation = operation;
        Status = status;
        UnknownOutcome = unknownOutcome;
        Detail = detail;
    }
}
