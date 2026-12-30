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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one class that fronts the Maxio SDK. Maxio is the system of record: nothing is stored locally, and
/// every "is this a repeat?" question is answered by reading Maxio.
/// </summary>
public class MaxioSubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    // Every write passes this: the SDK must never resend it on its own.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Turns _turns;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, Turns turns,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) => Read(ReadPlansAsync, ct);

    private async Task<PlanListResult> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = true;
        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct);

                foreach (var item in items)
                {
                    var p = item.Product;
                    if (p?.Handle is null) continue;
                    plans.Add(new PlanDto(p.Handle, p.Name ?? p.Handle, (p.PriceInCents ?? 0) / 100m, Describe(p)));
                }

                if (items.Count < PerPage) { truncated = false; break; }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, "list plans", write: false);
        }
        return new PlanListResult(plans, truncated);
    }

    private static string Describe(Product p) =>
        p.Interval is null || p.IntervalUnit is null ? "n/a" : $"{p.Interval} {p.IntervalUnit}";

    /// <summary>The handle must be one the configured family offers. A truncated list cannot reject anything.</summary>
    private async Task<PlanDto> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var list = await ReadPlansAsync(ct);
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (list.Truncated)
            throw new SubscriptionException(503, "The plan catalog could not be read completely; try again later.");
        throw new SubscriptionException(422, "That plan is not offered.");
    }

    // ---------------------------------------------------------------- read

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Shopper shopper, CancellationToken ct) =>
        Read<IReadOnlyList<SubscriptionDto>>(async token =>
        {
            var customerId = await FindCustomerId(shopper, token);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var subs = await ReadSubscriptions(customerId.Value, token);
            return subs.Select(ToDto).ToList();
        }, ct);

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(Shopper shopper, string? planHandle, CancellationToken ct) =>
        _turns.Take(shopper.UserId, async () =>
        {
            using var cts = new CancellationTokenSource(Budget);
            var token = cts.Token;
            var plan = await RequireOfferedPlan(planHandle, token);

            var customerId = await EnsureCustomer(shopper, token);

            var existing = FindLive(await ReadSubscriptions(customerId, token), plan.Handle);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe repeat: plan {Plan} already live, subscription {Id}", plan.Handle, existing.Id);
                return ToDto(existing);
            }

            Subscription created;
            try
            {
                var response = await _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                // Invoice-style collection: no card capture / 3-DS (the plans need no payment method).
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                            }
                        }
                    }, SendOnce, token);
                created = response.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
            {
                // Dropped connection, timeout, or a refusal: one more read may show this write took effect.
                if (IsAmbiguous(ex) || IsRefusal(ex))
                {
                    var found = await TryRead(async () => FindLive(await ReadSubscriptions(customerId, token), plan.Handle));
                    if (found is not null) return ToDto(found);
                }
                throw Translate(ex, "subscribe", write: true);
            }
            _logger.LogInformation("Subscribed to {Plan}: subscription {Id}", plan.Handle, created.Id);
            return ToDto(created);
        }, ct);

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(Shopper shopper, long subscriptionId, string? planHandle, CancellationToken ct) =>
        _turns.Take(shopper.UserId, async () =>
        {
            using var cts = new CancellationTokenSource(Budget);
            var token = cts.Token;
            var plan = await RequireOfferedPlan(planHandle, token);
            var (customerId, mine) = await RequireOwned(shopper, subscriptionId, token);

            if (IsLive(mine) && mine.Product?.Handle == plan.Handle)
                return ToDto(mine);

            try
            {
                var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = (int)subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, SendOnce, token);
                var sub = response.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
                _logger.LogInformation("Switched subscription {Id} to {Plan}", subscriptionId, plan.Handle);
                return ToDto(sub);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
            {
                if (IsAmbiguous(ex))
                {
                    var found = await TryRead(async () => (await ReadSubscriptions(customerId, token))
                        .FirstOrDefault(s => s.Id == subscriptionId && IsLive(s) && s.Product?.Handle == plan.Handle));
                    if (found is not null) return ToDto(found);
                }
                throw Translate(ex, "switch plan", write: true);
            }
        }, ct);

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(Shopper shopper, long subscriptionId, CancellationToken ct) =>
        _turns.Take(shopper.UserId, async () =>
        {
            using var cts = new CancellationTokenSource(Budget);
            var token = cts.Token;
            var (customerId, mine) = await RequireOwned(shopper, subscriptionId, token);

            if (IsCanceled(mine)) return ToDto(mine);

            try
            {
                var response = await _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                    {
                        SubscriptionId = (int)subscriptionId,
                        // Body left null: cancels immediately.
                    }, SendOnce, token);
                var sub = response.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
                _logger.LogInformation("Canceled subscription {Id}", subscriptionId);
                return ToDto(sub);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
            {
                if (IsAmbiguous(ex) || IsRefusal(ex))
                {
                    var found = await TryRead(async () => (await ReadSubscriptions(customerId, token))
                        .FirstOrDefault(s => s.Id == subscriptionId && IsCanceled(s)));
                    if (found is not null) return ToDto(found);
                }
                throw Translate(ex, "cancel", write: true);
            }
        }, ct);

    // ---------------------------------------------------------------- customer

    private async Task<int?> FindCustomerId(Shopper shopper, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = shopper.UserId },
                cancellationToken: ct);
            return response.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, "read customer", write: false);
        }
    }

    /// <summary>The customer stands for the user once for good: read, else create, else read again.</summary>
    private async Task<int> EnsureCustomer(Shopper shopper, CancellationToken ct)
    {
        var id = await FindCustomerId(shopper, ct);
        if (id is not null) return id.Value;

        var local = shopper.Email.Split('@')[0];
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "eShopOnWeb",
                            Email = shopper.Email,
                            Reference = shopper.UserId,
                        }
                    }
                }, SendOnce, ct);
            return response.Customer?.Id ?? throw new SubscriptionException(502, "Maxio returned no customer.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            if (IsAmbiguous(ex) || IsRefusal(ex))
            {
                var again = await TryRead(() => FindCustomerId(shopper, ct));
                if (again is not null) return again.Value;
            }
            throw Translate(ex, "create customer", write: true);
        }
    }

    // ---------------------------------------------------------------- helpers

    private async Task<IReadOnlyList<Subscription>> ReadSubscriptions(int customerId, CancellationToken ct)
    {
        try
        {
            var items = await _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);
            return items.Select(i => i.Subscription).Where(s => s is not null).Select(s => s!).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, "list subscriptions", write: false);
        }
    }

    /// <summary>Ownership: the id must be in the caller's own customer's subscription list; else 404.</summary>
    private async Task<(int CustomerId, Subscription Sub)> RequireOwned(Shopper shopper, long subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerId(shopper, ct);
        if (customerId is not null)
        {
            var mine = (await ReadSubscriptions(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (mine is not null) return (customerId.Value, mine);
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    private static bool IsCanceled(Subscription s) =>
        s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired;

    private static bool IsLive(Subscription s) =>
        s.State is not null && !IsCanceled(s) && s.State != SubscriptionState.FailedToCreate;

    private static Subscription? FindLive(IEnumerable<Subscription> subs, string handle) =>
        subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == handle);

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle ?? string.Empty,
        s.Product?.Name ?? s.Product?.Handle ?? string.Empty,
        (s.Product?.PriceInCents ?? s.ProductPriceInCents ?? 0) / 100m,
        s.State?.Value ?? "unknown",
        s.NextAssessmentAt,
        IsLive(s));

    private static bool IsAmbiguous(Exception ex) => ex is SdkConnectionException; // includes SdkTimeoutException

    private static bool IsRefusal(Exception ex) =>
        ex is ApiException api && (int)api.StatusCode is >= 400 and < 500 && ex is not ResponseDeserializationException;

    private async Task<T?> TryRead<T>(Func<Task<T?>> read)
    {
        try { return await read(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Confirmation read failed");
            return default;
        }
    }

    private static async Task<T> Read<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return await call(cts.Token);
    }

    /// <summary>One ladder for every call: provider failure -> caller-safe status and message.</summary>
    private SubscriptionException Translate(Exception ex, string what, bool write)
    {
        switch (ex)
        {
            case SubscriptionException se:
                return se;
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio {What}: unreadable response (HTTP {Status})", what, (int)rde.StatusCode);
                return (int)rde.StatusCode is >= 200 and < 300
                    ? new SubscriptionException(502, $"Could not {what}: the outcome is unknown.", ex)
                    : FromStatus(rde.StatusCode, what, null, ex);
            case ApiException api:
                var detail = Detail(api);
                _logger.Log((int)api.StatusCode >= 500 ? LogLevel.Error : LogLevel.Warning,
                    "Maxio {What} refused: HTTP {Status} {Detail}", what, (int)api.StatusCode, detail);
                return FromStatus(api.StatusCode, what, detail, ex);
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {What}: no usable answer", what);
                return new SubscriptionException(502, write
                    ? $"Could not {what}: Maxio did not answer, so the outcome is unknown. Check your subscriptions before retrying."
                    : $"Could not {what}: Maxio is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or unusable");
                return new SubscriptionException(502, "Billing provider unavailable.", ex);
            default:
                _logger.LogError(ex, "Maxio {What}: unexpected failure", what);
                return new SubscriptionException(500, "Unexpected error.", ex);
        }
    }

    private static SubscriptionException FromStatus(HttpStatusCode status, string what, string? detail, Exception ex)
    {
        var code = (int)status;
        // Our credentials / our quota: the caller did nothing wrong.
        if (code is 401 or 403) return new SubscriptionException(502, "Billing provider unavailable.", ex);
        if (code == 429) return new SubscriptionException(503, "Billing provider is busy; try again shortly.", ex);
        if (code is >= 400 and < 500)
            return new SubscriptionException(code, string.IsNullOrWhiteSpace(detail) ? $"Could not {what}." : $"Could not {what}: {detail}", ex);
        return new SubscriptionException(502, $"Could not {what}: billing provider error.", ex);
    }

    private static string? Detail(ApiException api)
    {
        switch (api)
        {
            case ApiException<CreateSubscriptionError> e:
                return e.Error.TryGetErrorListResponseModel(out var l1) ? string.Join("; ", l1.Errors) : null;
            case ApiException<MigrateSubscriptionProductError> e:
                return e.Error.TryGetErrorListResponseModel(out var l2) ? string.Join("; ", l2.Errors) : null;
            case ApiException<CancelSubscriptionError> e:
                if (e.Error.TryGetCancelSubscriptionErrorResponse(out var c))
                {
                    if (c.TryGetErrorListResponseModel(out var l3)) return string.Join("; ", l3.Errors);
                    if (c.TryGetSingleErrorResponseModel(out var s)) return s.Error;
                }
                return null;
            case ApiException<CreateCustomerError> e:
                return e.Error.TryGetCustomerErrorResponseModel(out var cm) ? "customer details were rejected" : null;
            default:
                return null;
        }
    }
}
