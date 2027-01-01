using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

/// <summary>
/// Subscription billing over Maxio Advanced Billing.
/// Every Maxio write goes out exactly once (<c>MaxRetries = 0</c>); a write whose outcome is unknown
/// (transport failure, timeout, 4xx) is settled by reading the record back by the caller's key.
/// Nothing per user/key/request is held in process memory.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;
    private const int RetentionDays = 30;

    /// <summary>Total time a caller waits for one endpoint call (several Maxio calls may be inside it).</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan RecoveryBudget = TimeSpan.FromSeconds(10);
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext db,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _db = db;
        _logger = logger;
    }

    // ------------------------------------------------------------------ public API

    public Task<SubscriptionPlanListing> ListPlansAsync(CancellationToken cancellationToken) =>
        Guard(cancellationToken, async () =>
        {
            using var cts = Reads(cancellationToken);
            return await LoadPlansAsync(cts.Token);
        });

    public Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken) =>
        Guard(cancellationToken, async () =>
        {
            using var cts = Reads(cancellationToken);
            var customer = await FindCustomerAsync(subscriber, cts.Token);
            if (customer?.Id is not int customerId)
            {
                return (IReadOnlyList<SubscriptionInfo>)Array.Empty<SubscriptionInfo>();
            }

            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cts.Token);
            return subs
                .Select(r => r.Subscription)
                .Where(s => s is not null && InConfiguredFamily(s))
                .Select(s => ToInfo(s!, null))
                .ToList();
        });

    public Task<SubscriptionInfo> SubscribeAsync(Subscriber subscriber, string planHandle, string? idempotencyKey, CancellationToken cancellationToken) =>
        Guard(cancellationToken, async () =>
        {
            var key = NormalizeKey(idempotencyKey);
            using var cts = Writes();
            var ct = cts.Token;

            var plan = await RequirePlanAsync(planHandle, ct);
            var customer = await EnsureCustomerAsync(subscriber, ct);
            var customerId = customer.Id!.Value;

            string reference;
            if (key is not null)
            {
                reference = key;
                var existing = await FindByReferenceAsync(reference, ct);
                if (existing is not null)
                {
                    // the first success for every caller under this key
                    if (existing.Customer?.Id != customerId)
                    {
                        throw new SubscriptionException(409, "This Idempotency-Key is already in use.");
                    }
                    if (!string.Equals(existing.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new SubscriptionException(409, "This Idempotency-Key was already used for a different plan.");
                    }
                    if (existing.State == SubscriptionState.FailedToCreate)
                    {
                        throw new SubscriptionException(422, "The earlier request under this Idempotency-Key failed. Retry with a new key.");
                    }
                    _logger.LogInformation("Subscribe replayed by key: subscription {SubscriptionId}", existing.Id);
                    return ToInfo(existing, plan);
                }
            }
            else
            {
                // keyless: the user already holds exactly what they asked for, live -> that is the answer
                var subs = await _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
                var live = subs.Select(r => r.Subscription)
                    .FirstOrDefault(s => s is not null && IsActive(s) && InConfiguredFamily(s)
                        && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase));
                if (live is not null)
                {
                    _logger.LogInformation("Subscribe found live subscription {SubscriptionId} on {Plan}", live.Id, plan.Handle);
                    return ToInfo(live, plan);
                }
                reference = Guid.NewGuid().ToString("N");
            }

            Subscription created;
            try
            {
                var response = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                Reference = reference,
                                // Sandbox plans take no card: collect by invoice (remittance) so signup needs no payment profile.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            }
                        }
                    },
                    SendOnce, ct);
                created = response.Subscription
                    ?? throw new SubscriptionException(502, "The billing provider returned an unreadable response.");
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                var found = await SettleAsync(key, _ => TryFindAsync(reference, customerId));
                if (found is null) throw;
                _logger.LogInformation("Subscribe settled by key after {Failure}: subscription {SubscriptionId}", ex.GetType().Name, found.Id);
                return ToInfo(found, plan);
            }

            if (key is not null)
            {
                // two first requests racing under one key: report the record the provider holds for the key
                var held = await TryFindAsync(reference, customerId);
                if (held is not null && held.Id != created.Id) created = held;
            }

            _logger.LogInformation("Subscribed: subscription {SubscriptionId} on {Plan}, state {State}", created.Id, plan.Handle, created.State?.Value);
            return ToInfo(created, plan);
        });

    public Task<SubscriptionInfo> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string planHandle, string? idempotencyKey, CancellationToken cancellationToken) =>
        Guard(cancellationToken, async () =>
        {
            var key = NormalizeKey(idempotencyKey);
            using var cts = Writes();
            var ct = cts.Token;

            if (key is not null)
            {
                var row = await FindRecordAsync(subscriber, "switch", key, ct);
                if (row is not null)
                {
                    if (row.SubscriptionId != subscriptionId || !string.Equals(row.TargetPlanHandle, planHandle?.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        throw new SubscriptionException(409, "This Idempotency-Key was already used for a different request.");
                    }
                    return Deserialize(row);
                }
            }

            var customer = await FindCustomerAsync(subscriber, ct) ?? throw NotFound();
            var current = await ReadOwnedAsync(subscriptionId, customer, ct);
            var plan = await RequirePlanAsync(planHandle, ct);

            if (!IsActive(current))
            {
                throw new SubscriptionException(422, "The subscription is not active and cannot be switched.");
            }

            Subscription result;
            if (string.Equals(current.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            {
                result = current; // already on the target plan; nothing to write
            }
            else
            {
                try
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                            }
                        },
                        SendOnce, ct);
                    result = response.Subscription
                        ?? throw new SubscriptionException(502, "The billing provider returned an unreadable response.");
                }
                catch (Exception ex) when (IsUnknownOutcome(ex))
                {
                    // A request racing under the same key may be carrying the write out right now: wait for its outcome.
                    var stored = await SettleAsync(key, async rc =>
                    {
                        var row = await FindRecordAsync(subscriber, "switch", key!, rc);
                        return row is null ? null : Deserialize(row);
                    });
                    if (stored is not null) return stored;
                    var reread = await SettleAsync(key, async _ =>
                    {
                        var r = await TryReadAsync(subscriptionId);
                        return r is not null && string.Equals(r.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) ? r : null;
                    });
                    if (reread is null) throw;
                    _logger.LogInformation("Switch settled by read after {Failure}: subscription {SubscriptionId}", ex.GetType().Name, subscriptionId);
                    result = reread;
                }
            }

            var info = ToInfo(result, plan);
            _logger.LogInformation("Switched subscription {SubscriptionId} to {Plan}, state {State}", subscriptionId, plan.Handle, info.State);
            return key is null ? info : await StoreAsync(subscriber, "switch", key, subscriptionId, plan.Handle, info, ct);
        });

    public Task<SubscriptionInfo> CancelAsync(Subscriber subscriber, int subscriptionId, string? idempotencyKey, CancellationToken cancellationToken) =>
        Guard(cancellationToken, async () =>
        {
            var key = NormalizeKey(idempotencyKey);
            using var cts = Writes();
            var ct = cts.Token;

            if (key is not null)
            {
                var row = await FindRecordAsync(subscriber, "cancel", key, ct);
                if (row is not null)
                {
                    if (row.SubscriptionId != subscriptionId)
                    {
                        throw new SubscriptionException(409, "This Idempotency-Key was already used for a different request.");
                    }
                    return Deserialize(row);
                }
            }

            var customer = await FindCustomerAsync(subscriber, ct) ?? throw NotFound();
            var current = await ReadOwnedAsync(subscriptionId, customer, ct);

            Subscription result;
            if (!IsActive(current))
            {
                result = current; // already ended; a second cancel would be refused by the provider
            }
            else
            {
                try
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new CancellationRequest { Subscription = new CancellationOptions() }
                        },
                        SendOnce, ct);
                    result = response.Subscription
                        ?? throw new SubscriptionException(502, "The billing provider returned an unreadable response.");
                }
                catch (Exception ex) when (IsUnknownOutcome(ex))
                {
                    var stored = await SettleAsync(key, async rc =>
                    {
                        var row = await FindRecordAsync(subscriber, "cancel", key!, rc);
                        return row is null ? null : Deserialize(row);
                    });
                    if (stored is not null) return stored;
                    var reread = await SettleAsync(key, async _ =>
                    {
                        var r = await TryReadAsync(subscriptionId);
                        return r is not null && !IsActive(r) ? r : null;
                    });
                    if (reread is null) throw;
                    _logger.LogInformation("Cancel settled by read after {Failure}: subscription {SubscriptionId}", ex.GetType().Name, subscriptionId);
                    result = reread;
                }
            }

            var info = ToInfo(result, null);
            _logger.LogInformation("Cancelled subscription {SubscriptionId}, state {State}", subscriptionId, info.State);
            return key is null ? info : await StoreAsync(subscriber, "cancel", key, subscriptionId, null, info, ct);
        });

    // ------------------------------------------------------------------ plans

    private async Task<SubscriptionPlanListing> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle!.Trim(),
                    Page = page,
                    PerPage = PlanPageSize,
                },
                cancellationToken: ct);

            foreach (var p in batch.Select(r => r.Product))
            {
                if (p.ArchivedAt is not null || string.IsNullOrWhiteSpace(p.Handle)) continue;
                plans.Add(new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents ?? 0,
                    p.Interval, p.IntervalUnit?.Value));
            }

            if (batch.Count < PlanPageSize) break;
            if (page >= MaxPlanPages)
            {
                truncated = true;
                _logger.LogWarning("Plan listing cut short after {Pages} pages", page);
                break;
            }
        }
        return new SubscriptionPlanListing(plans, truncated);
    }

    /// <summary>The plan must be one this app offers (the configured family's listing), never just one Maxio knows.</summary>
    private async Task<SubscriptionPlan> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new SubscriptionException(422, "planHandle is required.");
        }
        var listing = await LoadPlansAsync(ct);
        var plan = listing.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null) return plan;
        if (listing.IsTruncated)
        {
            throw new SubscriptionException(503, "The plan catalog is temporarily unavailable.");
        }
        throw new SubscriptionException(422, $"'{handle}' is not an available plan.");
    }

    // ------------------------------------------------------------------ customers

    private async Task<Customer?> FindCustomerAsync(Subscriber subscriber, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = subscriber.UserId }, cancellationToken: ct);
            return response.Customer;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>find -> create -> on a refusal, find again. The customer is keyed by the user's immutable id.</summary>
    private async Task<Customer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(subscriber, ct);
        if (existing?.Id is not null) return existing;

        var (first, last) = SplitName(subscriber);
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = last,
                            Email = subscriber.Email,
                            Reference = subscriber.UserId,
                        }
                    }
                },
                SendOnce, ct);
            if (response.Customer.Id is null) throw new SubscriptionException(502, "The billing provider returned an unreadable response.");
            return response.Customer;
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            using var recovery = new CancellationTokenSource(RecoveryBudget);
            Customer? found = null;
            try { found = await FindCustomerAsync(subscriber, recovery.Token); } catch (Exception) { /* the original error stands */ }
            if (found?.Id is null) throw;
            return found;
        }
    }

    private static (string First, string Last) SplitName(Subscriber s)
    {
        var local = (s.Email.Contains('@') ? s.Email[..s.Email.IndexOf('@')] : s.UserName).Trim();
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string v) => v.Length == 0 ? v : char.ToUpperInvariant(v[0]) + v[1..];
        var first = parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        var last = parts.Length > 1 ? Cap(string.Join(' ', parts.Skip(1))) : "Customer";
        return (first, last);
    }

    // ------------------------------------------------------------------ subscriptions

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            // match on the key itself, never trust "the first result"
            return string.Equals(response.Subscription?.Reference, reference, StringComparison.Ordinal) ? response.Subscription : null;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> TryFindAsync(string reference, int customerId)
    {
        using var recovery = new CancellationTokenSource(RecoveryBudget);
        try
        {
            var found = await FindByReferenceAsync(reference, recovery.Token);
            return found?.Customer?.Id == customerId ? found : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<Subscription?> TryReadAsync(int subscriptionId)
    {
        using var recovery = new CancellationTokenSource(RecoveryBudget);
        try
        {
            return (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: recovery.Token)).Subscription;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Reads a subscription and requires it to be the caller's and in the configured family; otherwise it does not exist for them.</summary>
    private async Task<Subscription> ReadOwnedAsync(int subscriptionId, Customer customer, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw NotFound();
        }
        if (sub is null || sub.Customer?.Id != customer.Id || !InConfiguredFamily(sub))
        {
            throw NotFound();
        }
        return sub;
    }

    private static SubscriptionException NotFound() => new(404, "Subscription not found.");

    private bool InConfiguredFamily(Subscription s) =>
        string.Equals(s.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsActive(Subscription s)
    {
        var state = s.State?.Value;
        return state is not null
            && state != SubscriptionState.Canceled.Value
            && state != SubscriptionState.Expired.Value
            && state != SubscriptionState.FailedToCreate.Value
            && state != SubscriptionState.TrialEnded.Value;
    }

    private static SubscriptionInfo ToInfo(Subscription s, SubscriptionPlan? fallback)
    {
        var product = s.Product;
        return new SubscriptionInfo(
            s.Id ?? 0,
            product?.Handle ?? fallback?.Handle ?? "",
            product?.Name ?? fallback?.Name ?? "",
            s.ProductPriceInCents ?? product?.PriceInCents ?? fallback?.PriceInCents ?? 0,
            s.State?.Value ?? "unknown",
            IsActive(s),
            s.CurrentPeriodEndsAt);
    }

    // ------------------------------------------------------------------ app-owned idempotency (switch, cancel)

    private static string NormalizeOperation(string op) => op;

    private Task<SubscriptionRequestRecord?> FindRecordAsync(Subscriber subscriber, string operation, string key, CancellationToken ct) =>
        _db.Set<SubscriptionRequestRecord>().AsNoTracking()
            .FirstOrDefaultAsync(r => r.UserId == subscriber.UserId && r.Operation == operation && r.IdempotencyKey == key, ct);

    private static SubscriptionInfo Deserialize(SubscriptionRequestRecord row) =>
        JsonSerializer.Deserialize<SubscriptionInfo>(row.OutcomeJson)!;

    private async Task<SubscriptionInfo> StoreAsync(Subscriber subscriber, string operation, string key, int subscriptionId,
        string? target, SubscriptionInfo info, CancellationToken ct)
    {
        // Keep the table bounded: drop old rows in small batches on the way in.
        var cutoff = DateTimeOffset.UtcNow.AddDays(-RetentionDays);
        var old = await _db.Set<SubscriptionRequestRecord>().Where(r => r.CreatedAt < cutoff).Take(100).ToListAsync(CancellationToken.None);
        _db.RemoveRange(old);

        _db.Add(new SubscriptionRequestRecord
        {
            UserId = subscriber.UserId,
            Operation = NormalizeOperation(operation),
            IdempotencyKey = key,
            SubscriptionId = subscriptionId,
            TargetPlanHandle = target,
            OutcomeJson = JsonSerializer.Serialize(info),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return info;
        }
        catch (DbUpdateException)
        {
            // another caller under the same key stored its success first: that one is the answer
            _db.ChangeTracker.Clear();
            var winner = await FindRecordAsync(subscriber, operation, key, CancellationToken.None);
            if (winner is null) throw;
            return Deserialize(winner);
        }
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>
    /// After a write failed with an unknown outcome: look once, and when the caller sent a key look again for a few seconds,
    /// because another request under the same key may still be carrying the write out.
    /// </summary>
    private static async Task<T?> SettleAsync<T>(string? key, Func<CancellationToken, Task<T?>> check) where T : class
    {
        using var recovery = new CancellationTokenSource(RecoveryBudget);
        var attempts = key is null ? 1 : 6;
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                if (await check(recovery.Token) is { } found) return found;
            }
            catch (Exception) when (!recovery.IsCancellationRequested)
            {
                // a failed look is not an answer; keep looking
            }
            if (i < attempts - 1) await Task.Delay(TimeSpan.FromSeconds(1), recovery.Token);
        }
        return null;
    }


    private static string? NormalizeKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        key = key.Trim();
        if (key.Length > 100)
        {
            throw new SubscriptionException(400, "Idempotency-Key must be at most 100 characters.");
        }
        return key;
    }

    /// <summary>Reads: cut off when the caller hangs up, and at the budget.</summary>
    private static CancellationTokenSource Reads(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>Writes: budget only, so a hang-up never cuts a write the provider is already carrying out.</summary>
    private static CancellationTokenSource Writes() => new(Budget);

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException || ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError };

    /// <summary>The single place SDK failures become caller-facing failures.</summary>
    private async Task<T> Guard<T>(CancellationToken requestAborted, Func<Task<T>> body)
    {
        try
        {
            return await body();
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex) when (ex.StatusCode is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices)
        {
            _logger.LogError(ex, "Maxio returned an unreadable success body ({Status})", (int)ex.StatusCode);
            throw new SubscriptionException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(503, "The billing provider did not answer in time. Try again.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio is unreachable");
            throw new SubscriptionException(503, "The billing provider is unreachable. Try again.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or rejected");
            throw new SubscriptionException(502, "The billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested)
        {
            _logger.LogError(ex, "Subscription call exceeded its time budget");
            throw new SubscriptionException(503, "The billing provider did not answer in time. Try again.", ex);
        }
    }

    private SubscriptionException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var messages = ExtractMessages(ex);
        var detail = messages.Count > 0 ? string.Join("; ", messages) : "The billing provider rejected the request.";

        // Our credentials, our quota, or the provider failing are not the caller's fault.
        if (status is 401 or 403)
        {
            _logger.LogError("Maxio refused our credentials ({Status}) on {Method} {Path}", status, ex.Method, ex.RequestUri?.AbsolutePath);
            return new SubscriptionException(502, "The billing provider is unavailable.", ex);
        }
        if (status == 429)
        {
            _logger.LogWarning("Maxio rate limit reached ({Status})", status);
            return new SubscriptionException(503, "The billing provider is busy. Try again shortly.", ex);
        }
        if (status == 404)
        {
            _logger.LogWarning("Maxio answered 404 on {Method} {Path}", ex.Method, ex.RequestUri?.AbsolutePath);
            return new SubscriptionException(404, "Not found.", ex);
        }
        if (status is >= 400 and < 500)
        {
            _logger.LogWarning("Maxio rejected {Method} {Path} with {Status}: {Detail}", ex.Method, ex.RequestUri?.AbsolutePath, status, detail);
            return new SubscriptionException(status is 400 or 422 ? 422 : 400, detail, ex);
        }
        _logger.LogError(ex, "Maxio answered {Status} on {Method} {Path}", status, ex.Method, ex.RequestUri?.AbsolutePath);
        return new SubscriptionException(502, "The billing provider failed to process the request.", ex);
    }

    private static IReadOnlyList<string> ExtractMessages(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return m.Errors;
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return m.Errors;
            case ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out var c)
                                                           && c.Errors is not null && c.Errors.TryGetListOfString(out var list):
                return list;
            default:
                return Array.Empty<string>();
        }
    }
}
