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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription billing on top of Maxio Advanced Billing (the system of record).
/// Ownership: the Maxio customer whose reference equals the caller's identity.
/// </summary>
internal sealed record CustomerRef(int Id);

public sealed class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 5;

    // Every write is sent once: the SDK must never resend it on its own.
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly StripedTurns _turns;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        StripedTurns turns, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanListResult> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(ct);
        return await Read(() => ReadPlansAsync(cts.Token));
    }

    private async Task<PlanListResult> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (string.IsNullOrWhiteSpace(p.Handle)) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanDto(p.Handle, p.Name ?? p.Handle, p.Description, cents, cents / 100m,
                    p.Interval, p.IntervalUnit?.Value));
            }

            if (items.Count < PlanPageSize) break;
            if (page == MaxPlanPages) truncated = true;
        }
        return new PlanListResult(plans, truncated);
    }

    private async Task RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var offered = await Read(() => ReadPlansAsync(ct));
        if (offered.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) return;
        if (offered.Truncated)
            throw new SubscriptionException(503, "The plan list is too long to verify the plan; try again later.");
        throw new SubscriptionException(400, $"Plan '{handle}' is not offered.");
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string identity, string? planHandle, CancellationToken ct)
    {
        var handle = string.IsNullOrWhiteSpace(planHandle) ? _settings.DefaultPlanHandle : planHandle.Trim();
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "A plan handle is required.");

        using var cts = Budget(ct);
        var token = cts.Token;
        await RequireOfferedPlanAsync(handle, token);

        return await _turns.TakeAsync(identity, async () =>
        {
            var customerId = await EnsureCustomerAsync(identity, token);

            Task<SubscriptionDto?> Existing() => FindLiveOnPlanAsync(customerId, handle, token);

            var repeat = await Existing();
            if (repeat != null) return repeat;

            var created = await Write(async () =>
                {
                    var r = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                // no card is captured: the subscription is billed by invoice (remittance)
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    }, WriteOnce, token);
                    return r.Subscription is { } s ? ToDto(s) : null;
                }, Existing, "subscribe");

            if (!IsLive(created.State) || created.State == SubscriptionState.AwaitingSignup.Value
                                       || created.State == SubscriptionState.Pending.Value)
                throw new SubscriptionException(502, $"The subscription was created but is in state '{created.State}'.");
            _logger.LogInformation("Subscribed customer {CustomerId} to {Plan}: subscription {Id} is {State}",
                customerId, handle, created.Id, created.State);
            return created;
        }, token);
    }

    // ---------------------------------------------------------------- read

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string identity, CancellationToken ct)
    {
        using var cts = Budget(ct);
        return await Read(async () =>
        {
            var customerId = await FindCustomerIdAsync(identity, cts.Token);
            if (customerId is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            return await ListSubscriptionsAsync(customerId.Value, cts.Token);
        });
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchPlanAsync(string identity, int subscriptionId, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var handle = planHandle.Trim();

        using var cts = Budget(ct);
        var token = cts.Token;
        await RequireOfferedPlanAsync(handle, token);

        return await _turns.TakeAsync(identity, async () =>
        {
            var current = await RequireOwnedAsync(identity, subscriptionId, token);
            if (current.PlanHandle == handle && IsLive(current.State)) return current;
            if (!IsLive(current.State))
                throw new SubscriptionException(409, "The subscription is no longer active and cannot be switched.");

            var customerId = (await FindCustomerIdAsync(identity, token))!.Value;
            Task<SubscriptionDto?> Moved() => FindOwnedAsync(customerId, subscriptionId, token, s =>
                s.PlanHandle == handle && IsLive(s.State));

            var result = await Write(async () =>
                {
                    var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle },
                        },
                    }, WriteOnce, token);
                    return r.Subscription is { } s ? ToDto(s) : null;
                }, Moved, "switch");

            _logger.LogInformation("Switched subscription {Id} to {Plan}", subscriptionId, handle);
            return result;
        }, token);
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string identity, int subscriptionId, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;

        return await _turns.TakeAsync(identity, async () =>
        {
            var current = await RequireOwnedAsync(identity, subscriptionId, token);
            if (!IsLive(current.State)) return current; // already canceled: that is the answer

            var customerId = (await FindCustomerIdAsync(identity, token))!.Value;
            Task<SubscriptionDto?> Canceled() => FindOwnedAsync(customerId, subscriptionId, token,
                s => !IsLive(s.State));

            var result = await Write(async () =>
                {
                    var r = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                    }, WriteOnce, token);
                    return r.Subscription is { } s ? ToDto(s) : null;
                }, Canceled, "cancel");

            _logger.LogInformation("Canceled subscription {Id}", subscriptionId);
            return result;
        }, token);
    }

    // ---------------------------------------------------------------- customer / lookups

    private async Task<int?> FindCustomerIdAsync(string identity, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = identity }, cancellationToken: ct);
            return r.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not SubscriptionException and not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private async Task<int> EnsureCustomerAsync(string identity, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(identity, ct);
        if (existing != null) return existing.Value;

        var (first, last) = SplitName(identity);
        var created = await Write(async () =>
            {
                var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = last,
                            Email = identity,
                            Reference = identity,
                        },
                    },
                }, WriteOnce, ct);
                return r.Customer?.Id is { } id ? new CustomerRef(id) : null;
            }, async () => await FindCustomerIdAsync(identity, ct) is { } id ? new CustomerRef(id) : null, "create customer");
        return created.Id;
    }

    private static (string First, string Last) SplitName(string identity)
    {
        var local = identity.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        if (parts.Length == 0) return ("Shopper", "Shopper");
        return parts.Length == 1 ? (Cap(parts[0]), "Shopper") : (Cap(parts[0]), Cap(parts[^1]));
    }

    private async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        try
        {
            var items = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
            return items.Where(i => i.Subscription != null).Select(i => ToDto(i.Subscription!)).ToList();
        }
        catch (Exception ex) when (ex is not SubscriptionException and not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private async Task<SubscriptionDto?> FindLiveOnPlanAsync(int customerId, string handle, CancellationToken ct) =>
        (await ListSubscriptionsAsync(customerId, ct))
        .FirstOrDefault(s => s.PlanHandle == handle && IsLive(s.State));

    private async Task<SubscriptionDto?> FindOwnedAsync(int customerId, int id, CancellationToken ct,
        Func<SubscriptionDto, bool> match) =>
        (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => s.Id == id && match(s));

    private async Task<SubscriptionDto> RequireOwnedAsync(string identity, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(identity, ct);
        var owned = customerId is null
            ? null
            : (await ListSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
        // missing and not-yours answer alike so ids cannot be probed
        return owned ?? throw new SubscriptionException(404, "Subscription not found.");
    }

    // ---------------------------------------------------------------- helpers

    private CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        return cts;
    }

    private static bool IsLive(string state) =>
        state != SubscriptionState.Canceled.Value && state != SubscriptionState.Expired.Value
        && state != SubscriptionState.FailedToCreate.Value;

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0;
        return new SubscriptionDto(
            s.Id ?? 0,
            s.Product?.Handle ?? string.Empty,
            s.Product?.Name ?? s.Product?.Handle ?? string.Empty,
            cents,
            cents / 100m,
            s.State?.Value ?? string.Empty,
            s.NextAssessmentAt,
            s.CurrentPeriodEndsAt,
            s.CanceledAt);
    }

    private async Task<T> Read<T>(Func<Task<T>> read)
    {
        try { return await read(); }
        catch (Exception ex) when (ex is not SubscriptionException and not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>
    /// Sends a write once. After a dropped connection/timeout, or a 422 refusal (exists / in progress / already
    /// in that state), the confirm read decides: a match is the success. Any other error answer stands.
    /// </summary>
    private async Task<T> Write<T>(Func<Task<T?>> write, Func<Task<T?>> confirm, string what) where T : class
    {
        try
        {
            var r = await write();
            if (r != null) return r;
            return await ConfirmOrThrow(confirm, what, null);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            // the provider did it; only the body was unreadable
            return await ConfirmOrThrow(confirm, what, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            return await ConfirmOrThrow(confirm, what, ex);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity || ex.StatusCode == HttpStatusCode.Conflict)
        {
            T? match = null;
            try { match = await confirm(); } catch (Exception) { /* keep the refusal */ }
            if (match != null) return match;
            throw Translate(ex);
        }
        catch (Exception ex)
        {
            throw Translate(ex);
        }
    }

    private async Task<T> ConfirmOrThrow<T>(Func<Task<T?>> confirm, string what, Exception? cause) where T : class
    {
        T? match = null;
        try { match = await confirm(); } catch (Exception) { /* outcome stays unknown */ }
        if (match != null) return match;
        _logger.LogError(cause, "Maxio {What}: outcome unknown", what);
        throw new SubscriptionException(502, "The outcome of the request is unknown; please check your subscriptions before retrying.");
    }

    private SubscriptionException Translate(Exception ex)
    {
        switch (ex)
        {
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio request timed out");
                return new SubscriptionException(504, "The billing system did not answer in time.");
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new SubscriptionException(502, "The billing system is unreachable.");
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new SubscriptionException(502, "The billing system is unavailable.");
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                _logger.LogWarning(ex, "Maxio answered {Status} for {Method} {Uri}", status, api.Method, api.RequestUri?.AbsolutePath);
                if (status is 401 or 403) return new SubscriptionException(502, "The billing system is unavailable.");
                if (status == 429) return new SubscriptionException(503, "The billing system is busy; try again shortly.");
                if (status == 404) return new SubscriptionException(404, "Not found.");
                if (status is >= 400 and < 500)
                    return new SubscriptionException(status == 422 ? 422 : 400, ErrorText(api) ?? "The billing system refused the request.");
                return new SubscriptionException(502, "The billing system failed to process the request.");
            }
            default:
                _logger.LogError(ex, "Unexpected billing failure");
                return new SubscriptionException(500, "Unexpected error.");
        }
    }

    private static string? ErrorText(ApiException ex)
    {
        ErrorListResponseModel? list = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e: e.Error.TryGetErrorListResponseModel(out list); break;
            case ApiException<MigrateSubscriptionProductError> e: e.Error.TryGetErrorListResponseModel(out list); break;
        }
        return list is { Errors.Count: > 0 } ? string.Join("; ", list.Errors) : null;
    }
}
