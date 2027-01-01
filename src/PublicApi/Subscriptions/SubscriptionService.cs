using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<ListPlansResponse> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, string? idempotencyKey, CancellationToken ct);
    Task<ListSubscriptionsResponse> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string? planHandle, string? idempotencyKey, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, string? idempotencyKey, CancellationToken ct);
}

/// <summary>
/// Subscription billing on top of Maxio Advanced Billing. The Maxio customer stands for the eShop user
/// (customer.reference = the JWT name claim); every write goes to Maxio once (no SDK retries) and an
/// unknown outcome is settled by reading the record back by the caller's key.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private static readonly Regex KeyShape = new("^[A-Za-z0-9._:\\-]{1,100}$", RegexOptions.Compiled);
    private static readonly HashSet<string> EndOfLife = new(StringComparer.OrdinalIgnoreCase)
        { "canceled", "expired", "failed_to_create", "on_hold", "suspended", "trial_ended" };

    private const int PlanPerPage = 200;
    private const int PlanMaxPages = 10;
    private const int SubsPerPage = 200;
    private const int SubsMaxPages = 5;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(75);
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(60) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var (products, truncated) = await ReadAsync(c => WalkOfferedAsync(c), ct);
        return new ListPlansResponse
        {
            Truncated = truncated,
            Plans = products.Select(p => new PlanDto
            {
                Handle = p.Handle!,
                Name = p.Name,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit?.Value
            }).ToList()
        };
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, string? idempotencyKey, CancellationToken ct)
    {
        var suppliedKey = ValidateKey(idempotencyKey);
        var plan = RequirePlan(planHandle);
        await EnsureOfferedAsync(plan, ct);

        var customerId = await ReadAsync(async c => await ResolveCustomerAsync(userName, create: true, c), ct)
            ?? throw new SubscriptionException(502, "Billing customer could not be resolved.");

        // The same key is the same request: whatever landed under it is the answer for every caller.
        if (suppliedKey is not null)
        {
            var prior = await ReadAsync(c => FindByReferenceAsync(suppliedKey, c), ct);
            if (prior is not null) return ReplayFor(prior, customerId);
        }

        // What the user holds now: exactly what they asked for, live, is the answer (no second subscription).
        var (owned, _) = await ReadAsync(c => ListOwnedAsync(customerId, c), ct);
        var held = owned.FirstOrDefault(s => IsHeld(s) && string.Equals(s.Product?.Handle, plan, StringComparison.OrdinalIgnoreCase));
        if (held is not null) return ToDto(held);

        var key = suppliedKey ?? Guid.NewGuid().ToString("N");
        var body = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscription
            {
                ProductHandle = plan,
                CustomerId = customerId,
                Reference = key,
                PaymentCollectionMethod = CollectionMethodFor(_settings.PaymentCollectionMethod)
            }
        };
        body.AdditionalProperties.Set("uniqueness_token", key);

        Subscription created;
        try
        {
            var response = await WriteAsync(c => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest { Body = body }, SendOnce, c));
            created = response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
        }
        catch (Exception ex) when (ex is SdkException)
        {
            // Unknown outcome or refusal: find by the key we sent. Found is the success, otherwise the error stands.
            var found = await SettleAsync(() => FindSettledAsync(key), ex);
            if (found is null) throw Translate(ex);
            created = found;
        }

        _logger.LogInformation("Maxio subscribe: subscription {SubscriptionId} plan {Plan} state {State} key {Key}",
            created.Id, plan, created.State?.Value, key);
        return ToDto(created);
    }

    // -------------------------------------------------------------- list own

    public async Task<ListSubscriptionsResponse> ListMineAsync(string userName, CancellationToken ct)
    {
        var customerId = await ReadAsync(c => ResolveCustomerAsync(userName, create: false, c), ct);
        if (customerId is null) return new ListSubscriptionsResponse();
        var (owned, truncated) = await ReadAsync(c => ListOwnedAsync(customerId.Value, c), ct);
        return new ListSubscriptionsResponse { Truncated = truncated, Subscriptions = owned.Select(ToDto).ToList() };
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string? planHandle, string? idempotencyKey, CancellationToken ct)
    {
        var suppliedKey = ValidateKey(idempotencyKey);
        var target = RequirePlan(planHandle);
        await EnsureOfferedAsync(target, ct);

        var (current, _) = await RequireOwnedAsync(userName, subscriptionId, ct);

        if (suppliedKey is not null && await ReplayAsync(suppliedKey, "switch", userName, subscriptionId, ct) is { } replay)
            return replay;

        if (string.Equals(current.Product?.Handle, target, StringComparison.OrdinalIgnoreCase))
            return ToDto(current);   // already on it: nothing to migrate
        if (!IsHeld(current))
            throw new SubscriptionException(409, $"Subscription is {current.State?.Value} and cannot change plan.");

        var key = suppliedKey ?? Guid.NewGuid().ToString("N");
        var body = new SubscriptionProductMigrationRequest
        {
            Migration = new SubscriptionProductMigration { ProductHandle = target, PreservePeriod = false }
        };
        body.AdditionalProperties.Set("uniqueness_token", key);

        Subscription result;
        try
        {
            var response = await WriteAsync(c => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest { SubscriptionId = subscriptionId, Body = body }, SendOnce, c));
            result = response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
        }
        catch (Exception ex) when (ex is SdkException)
        {
            var live = await SettleAsync(async () =>
            {
                var s = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                return string.Equals(s?.Product?.Handle, target, StringComparison.OrdinalIgnoreCase) ? s : null;
            }, ex);
            if (live is null) throw Translate(ex);
            result = live;
        }

        var dto = ToDto(result);
        await RememberAsync(suppliedKey, "switch", userName, subscriptionId, target, dto);
        _logger.LogInformation("Maxio switch: subscription {SubscriptionId} -> {Plan} key {Key}", subscriptionId, target, key);
        return dto;
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, string? idempotencyKey, CancellationToken ct)
    {
        var suppliedKey = ValidateKey(idempotencyKey);
        var (current, _) = await RequireOwnedAsync(userName, subscriptionId, ct);

        if (suppliedKey is not null && await ReplayAsync(suppliedKey, "cancel", userName, subscriptionId, ct) is { } replay)
            return replay;

        if (!IsHeld(current)) return ToDto(current);   // already not active

        var key = suppliedKey ?? Guid.NewGuid().ToString("N");
        var body = new CancellationRequest { Subscription = new CancellationOptions() };
        body.AdditionalProperties.Set("uniqueness_token", key);

        Subscription result;
        try
        {
            var response = await WriteAsync(c => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = subscriptionId, Body = body }, SendOnce, c));
            result = response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
        }
        catch (Exception ex) when (ex is SdkException)
        {
            var live = await SettleAsync(async () =>
            {
                var s = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                return s is not null && !IsHeld(s) ? s : null;
            }, ex);
            if (live is null) throw Translate(ex);
            result = live;
        }

        var dto = ToDto(result);
        await RememberAsync(suppliedKey, "cancel", userName, subscriptionId, null, dto);
        _logger.LogInformation("Maxio cancel: subscription {SubscriptionId} state {State} key {Key}", subscriptionId, dto.State, key);
        return dto;
    }

    // ================================================================ helpers

    private static MaxioAdvancedBilling.Models.Enums.CollectionMethod CollectionMethodFor(string? configured) =>
        string.Equals(configured?.Trim(), "invoice", StringComparison.OrdinalIgnoreCase)
            ? MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice
            : MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance;

    private static string? ValidateKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        key = key.Trim();
        if (!KeyShape.IsMatch(key))
            throw new SubscriptionException(400, "Idempotency-Key must be 1-100 characters of letters, digits and . _ : -");
        return key;
    }

    private static string RequirePlan(string? planHandle) =>
        string.IsNullOrWhiteSpace(planHandle)
            ? throw new SubscriptionException(400, "planHandle is required.")
            : planHandle.Trim();

    private static bool IsHeld(Subscription s) => s.State is not null && !EndOfLife.Contains(s.State.Value);

    private SubscriptionDto ReplayFor(Subscription prior, int customerId)
    {
        if (prior.Customer?.Id != customerId)
            throw new SubscriptionException(409, "Idempotency-Key is already in use.");
        return ToDto(prior);
    }

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        State = s.State?.Value,
        NextBillingAt = IsHeld(s) ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
        Reference = s.Reference
    };

    // ----- bounded calls: one home for the total budget

    private static async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReadBudget);
        try { return await call(cts.Token); }
        catch (SubscriptionException) { throw; }
        catch (Exception ex) when (ex is SdkException) { throw Translate(ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new SubscriptionException(504, "Billing provider did not answer in time."); }
    }

    /// <summary>A write runs on the budget alone, so a caller hanging up never cuts a write Maxio may be carrying out.</summary>
    private static async Task<T> WriteAsync<T>(Func<CancellationToken, Task<T>> call)
    {
        using var cts = new CancellationTokenSource(WriteBudget);
        try { return await call(cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        { throw new SdkTimeoutException("Write exceeded its budget.")
            { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://maxio.invalid/"), Timeout = WriteBudget }; }
    }

    /// <summary>
    /// After a failed write: only a transport failure, timeout or 4xx is settled by looking the record up; a 5xx stands.
    /// A provider 409 (duplicate in flight) gets a few bounded re-reads.
    /// </summary>
    private async Task<T?> SettleAsync<T>(Func<Task<T?>> find, Exception cause) where T : class
    {
        if (cause is ApiException { StatusCode: >= System.Net.HttpStatusCode.InternalServerError }) return null;
        if (cause is ApiException api && (int)api.StatusCode < 400) return null;   // unreadable 2xx: cannot tell either
        var attempts = cause is ApiException { StatusCode: System.Net.HttpStatusCode.Conflict } ? 3 : 1;
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                var found = await find();
                if (found is not null) return found;
            }
            catch (Exception ex) when (ex is SdkException or SubscriptionException)
            {
                _logger.LogWarning(ex, "Maxio lookup after a failed write also failed");
                return null;
            }
            if (i < attempts - 1) await Task.Delay(TimeSpan.FromSeconds(1));
        }
        return null;
    }

    private static SubscriptionException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                if (status is 401 or 403) return new SubscriptionException(502, "Billing provider is unavailable.", ex);
                if (status == 429) return new SubscriptionException(503, "Billing provider is temporarily unavailable.", ex);
                if (ex is ResponseDeserializationException || status < 400)
                    return new SubscriptionException(502, "The billing provider returned a response that could not be processed.", ex);
                if (status is >= 400 and < 500) return new SubscriptionException(status == 404 ? 404 : (status == 409 ? 409 : 422), Describe(api), ex);
                return new SubscriptionException(502, "Billing provider error.", ex);
            case SdkTimeoutException:
                return new SubscriptionException(504, "Billing provider did not answer in time; the outcome may be unknown, retry with the same Idempotency-Key.", ex);
            case SdkConnectionException:
                return new SubscriptionException(502, "Billing provider is unreachable; the outcome may be unknown, retry with the same Idempotency-Key.", ex);
            default: // AuthSchemeException and anything else from the SDK: our credentials, not the caller's fault
                return new SubscriptionException(502, "Billing provider is unavailable.", ex);
        }
    }

    private static string Describe(ApiException api)
    {
        string? text = api switch
        {
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null,
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null,
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var m)
                ? m.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : "The subscription could not be canceled."
                : null,
            _ => null
        };
        return string.IsNullOrWhiteSpace(text) ? $"The billing provider rejected the request (HTTP {(int)api.StatusCode})." : text;
    }

    // ----- plans (the offered set)

    private async Task<(List<Product> Products, bool Truncated)> WalkOfferedAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= PlanMaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPerPage
                }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p is { Handle: not null })!);
            if (batch.Count < PlanPerPage) return (all, false);
        }
        return (all, true);
    }

    private async Task EnsureOfferedAsync(string handle, CancellationToken ct)
    {
        var (products, truncated) = await ReadAsync(c => WalkOfferedAsync(c), ct);
        if (products.Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase))) return;
        if (truncated) throw new SubscriptionException(503, "The plan catalog is too large to confirm the plan right now.");
        throw new SubscriptionException(400, $"Plan '{handle}' is not offered.");
    }

    // ----- customers

    private async Task<int?> ResolveCustomerAsync(string userName, bool create, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(userName, ct);
        if (existing is not null || !create) return existing;

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new SubscriptionException(409, "Your account has no email address, which billing requires.");
        var local = email.Split('@')[0];

        try
        {
            var created = await WriteAsync(c => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "User",
                            Email = email,
                            Reference = userName
                        }
                    }
                }, SendOnce, c));
            if (created.Customer?.Id is int id) return id;
        }
        catch (Exception ex) when (ex is SdkException)
        {
            // find -> create -> on a refusal (e.g. the reference already exists) find again
            var again = await SettleAsync(async () => await FindCustomerAsync(userName, CancellationToken.None) is int i ? (object)i : null, ex);
            if (again is int found) return found;
            throw Translate(ex);
        }
        return await FindCustomerAsync(userName, ct);
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ----- subscriptions

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>A duplicate can land while the first request is still creating: wait briefly for it to settle.</summary>
    private async Task<Subscription?> FindSettledAsync(string reference)
    {
        var found = await FindByReferenceAsync(reference, CancellationToken.None);
        for (var i = 0; i < 4 && found?.State is not null && found.State.Is("pending"); i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            found = await FindByReferenceAsync(reference, CancellationToken.None) ?? found;
        }
        return found;
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private bool InFamily(Subscription s) =>
        string.Equals(s.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase);

    private async Task<(List<Subscription> Subscriptions, bool Truncated)> ListOwnedAsync(int customerId, CancellationToken ct)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= SubsMaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = SubsPerPage }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Subscription).Where(s => s is not null && InFamily(s!))!);
            if (batch.Count < SubsPerPage) return (all, false);
        }
        return (all, true);
    }

    /// <summary>The subscription must belong to the caller (their customer, the configured family); otherwise not found.</summary>
    private async Task<(Subscription Subscription, int CustomerId)> RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(404, "Subscription not found.");
        var customerId = await ReadAsync(c => ResolveCustomerAsync(userName, create: false, c), ct) ?? throw notFound;
        var (owned, truncated) = await ReadAsync(c => ListOwnedAsync(customerId, c), ct);
        var hit = owned.FirstOrDefault(s => s.Id == subscriptionId);
        if (hit is not null) return (hit, customerId);
        if (!truncated) throw notFound;

        var read = await ReadAsync(c => ReadSubscriptionAsync(subscriptionId, c), ct);
        if (read is not null && read.Customer?.Id == customerId && InFamily(read)) return (read, customerId);
        throw notFound;
    }

    // ----- caller keys for writes that carry no provider key member (switch, cancel)

    private async Task<SubscriptionDto?> ReplayAsync(string key, string operation, string userName, int subscriptionId, CancellationToken ct)
    {
        var row = await _db.MaxioWriteKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Key == key, ct);
        if (row is null) return null;
        if (row.CallerReference != userName || row.Operation != operation || row.SubscriptionId != subscriptionId)
            throw new SubscriptionException(409, "Idempotency-Key is already in use.");
        return JsonSerializer.Deserialize<SubscriptionDto>(row.ResultJson);
    }

    private async Task RememberAsync(string? key, string operation, string userName, int subscriptionId, string? target, SubscriptionDto dto)
    {
        if (key is null) return;
        try
        {
            _db.MaxioWriteKeys.Add(new MaxioWriteKey
            {
                Key = key, Operation = operation, CallerReference = userName, SubscriptionId = subscriptionId,
                TargetHandle = target, ResultJson = JsonSerializer.Serialize(dto), CreatedAt = DateTimeOffset.UtcNow
            });
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // a concurrent request under the same key stored its (identical) outcome first
            _logger.LogInformation(ex, "Write key {Key} already stored", key);
        }
    }
}
