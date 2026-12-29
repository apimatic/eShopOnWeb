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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing (the system of record).
/// No local persistence: ownership and repeat checks are answered live from Maxio.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int PlanPageCap = 10;

    /// <summary>Shared retries-off options: every write goes out once.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Turns _turns;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        Turns turns,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _logger = logger;
    }

    private TimeSpan Budget => TimeSpan.FromSeconds(_settings.RequestBudgetSeconds);

    // ---------------------------------------------------------------- plans

    public Task<PlansResult> GetPlansAsync(CancellationToken ct) =>
        Guarded(ct, readOnly: true, write: false, token => WalkPlansAsync(token));

    private async Task<PlansResult> WalkPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                },
                cancellationToken: ct);

            foreach (var item in batch)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle)) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new SubscriptionPlanDto(p.Handle, p.Name ?? p.Handle, cents / 100m, cents, p.Interval, p.IntervalUnit?.Value));
            }

            if (batch.Count < PlanPageSize) break;
            if (page >= PlanPageCap) { truncated = true; break; }
        }
        return new PlansResult(plans, truncated);
    }

    /// <summary>Invariant I1: a plan handle must be one this application offers.</summary>
    private async Task EnsureOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        var offered = await WalkPlansAsync(ct);
        if (offered.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (offered.Truncated)
            throw new SubscriptionException(502, "The plan catalog could not be fully read; try again later.");
        throw new SubscriptionException(422, $"'{planHandle}' is not an available subscription plan.");
    }

    // ---------------------------------------------------------------- reads

    public Task<IReadOnlyList<SubscriptionDto>> ListAsync(SubscriptionCaller caller, CancellationToken ct) =>
        Guarded(ct, readOnly: true, write: false, async token =>
        {
            var customer = await FindCustomerAsync(caller.Reference, token);
            if (customer is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListOwnedAsync(customer.Id!.Value, token);
            return subs.Select(ToDto).ToList();
        });

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(SubscriptionCaller caller, string planHandle, Guid correlationId, CancellationToken ct) =>
        Guarded(ct, readOnly: false, write: true, token =>
            _turns.Take(caller.Reference, async () =>
            {
                await EnsureOfferedPlanAsync(planHandle, token);
                var customerId = await EnsureCustomerAsync(caller, correlationId, token);

                // Repeat: the caller already holds a live subscription to this plan -> that is the answer.
                var existing = FindLive(await ListOwnedAsync(customerId, token), planHandle);
                if (existing is not null)
                    return ToDto(await ReadAsync(existing.Id!.Value, token));

                Subscription created;
                try
                {
                    created = (await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        },
                        requestOptions: SendOnce,
                        cancellationToken: token)).Subscription!;
                }
                catch (Exception ex) when (IsAmbiguous(ex) || IsRefusal(ex))
                {
                    // Outcome unknown, or Maxio said it exists / is in progress: read once more.
                    var match = FindLive(await ListOwnedAsync(customerId, token), planHandle);
                    if (match is null) throw;
                    created = match;
                }

                _logger.LogInformation("[{Correlation}] Subscribed customer {CustomerId} to {Plan}: subscription {SubscriptionId}",
                    correlationId, customerId, planHandle, created.Id);
                return ToDto(await ReadAsync(created.Id!.Value, token));
            }, token));

    private async Task<int> EnsureCustomerAsync(SubscriptionCaller caller, Guid correlationId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(caller.Reference, ct);
        if (customer is not null) return customer.Id!.Value;

        var (first, last) = Names(caller);
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = last,
                            Email = caller.Email,
                            Reference = caller.Reference,
                        },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: ct);
            _logger.LogInformation("[{Correlation}] Created Maxio customer {CustomerId}", correlationId, created.Customer.Id);
            return created.Customer.Id!.Value;
        }
        catch (Exception ex) when (IsAmbiguous(ex) || IsRefusal(ex))
        {
            var match = await FindCustomerAsync(caller.Reference, ct);
            if (match is null) throw;
            return match.Id!.Value;
        }
    }

    private static (string First, string Last) Names(SubscriptionCaller caller)
    {
        if (!string.IsNullOrWhiteSpace(caller.FirstName) && !string.IsNullOrWhiteSpace(caller.LastName))
            return (caller.FirstName.Trim(), caller.LastName.Trim());
        var local = caller.Email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        var first = !string.IsNullOrWhiteSpace(caller.FirstName) ? caller.FirstName.Trim() : parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        var last = !string.IsNullOrWhiteSpace(caller.LastName) ? caller.LastName.Trim() : parts.Length > 1 ? Cap(parts[^1]) : "Customer";
        return (first, last);
    }

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(SubscriptionCaller caller, int subscriptionId, string planHandle, Guid correlationId, CancellationToken ct) =>
        Guarded(ct, readOnly: false, write: true, token =>
            _turns.Take(caller.Reference, async () =>
            {
                await EnsureOfferedPlanAsync(planHandle, token);
                var owned = await RequireOwnedAsync(caller, subscriptionId, token);

                // Repeat: already live on the target plan.
                if (OnPlan(owned, planHandle)) return ToDto(await ReadAsync(subscriptionId, token));
                if (!IsLive(owned)) throw new SubscriptionException(422, "The subscription is not active.");

                try
                {
                    await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                            },
                        },
                        requestOptions: SendOnce,
                        cancellationToken: token);
                }
                catch (Exception ex) when (IsAmbiguous(ex))
                {
                    var now = await ReadAsync(subscriptionId, token);
                    if (!OnPlan(now, planHandle)) throw;
                }

                _logger.LogInformation("[{Correlation}] Switched subscription {SubscriptionId} to {Plan}", correlationId, subscriptionId, planHandle);
                return ToDto(await ReadAsync(subscriptionId, token));
            }, token));

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(SubscriptionCaller caller, int subscriptionId, Guid correlationId, CancellationToken ct) =>
        Guarded(ct, readOnly: false, write: true, token =>
            _turns.Take(caller.Reference, async () =>
            {
                var owned = await RequireOwnedAsync(caller, subscriptionId, token);
                if (owned.State == SubscriptionState.Canceled) return ToDto(await ReadAsync(subscriptionId, token));

                try
                {
                    await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        requestOptions: SendOnce,
                        cancellationToken: token);
                }
                catch (Exception ex) when (IsAmbiguous(ex))
                {
                    var now = await ReadAsync(subscriptionId, token);
                    if (now.State != SubscriptionState.Canceled) throw;
                }

                _logger.LogInformation("[{Correlation}] Canceled subscription {SubscriptionId}", correlationId, subscriptionId);
                return ToDto(await ReadAsync(subscriptionId, token));
            }, token));

    // ---------------------------------------------------------------- Maxio helpers

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListOwnedAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null && s.Id.HasValue).Select(s => s!).ToList();
    }

    /// <summary>Invariant I2: the id must be one of the caller's own subscriptions; anything else is a 404.</summary>
    private async Task<Subscription> RequireOwnedAsync(SubscriptionCaller caller, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(caller.Reference, ct);
        var owned = customer is null ? null : (await ListOwnedAsync(customer.Id!.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
        return owned ?? throw new SubscriptionException(404, "Subscription not found.");
    }

    private async Task<Subscription> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        return response.Subscription
            ?? throw new SubscriptionException(502, "Billing returned an empty subscription.");
    }

    private static bool IsLive(Subscription s) =>
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired
          || s.State == SubscriptionState.FailedToCreate || s.State == SubscriptionState.TrialEnded);

    private static bool OnPlan(Subscription s, string handle) =>
        IsLive(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static Subscription? FindLive(IEnumerable<Subscription> subs, string handle) =>
        subs.FirstOrDefault(s => OnPlan(s, handle));

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id!.Value,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents.HasValue ? s.ProductPriceInCents.Value / 100m : null,
        s.State?.Value,
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CanceledAt);

    // ---------------------------------------------------------------- error handling

    /// <summary>The write may have been carried out: a dropped connection or a timeout.</summary>
    private static bool IsAmbiguous(Exception ex) => ex is SdkConnectionException;   // SdkTimeoutException derives from it

    /// <summary>Maxio refused the write with a 4xx (e.g. "already exists").</summary>
    private static bool IsRefusal(Exception ex) =>
        ex is ApiException api && (int)api.StatusCode is 409 or 422;

    private async Task<T> Guarded<T>(CancellationToken ct, bool readOnly, bool write, Func<CancellationToken, Task<T>> work)
    {
        // A read stops when the caller hangs up; a write runs on the budget alone so a hang-up
        // never cuts it after Maxio may have acted.
        using var cts = readOnly ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && readOnly)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw Fail(504, write ? "The billing system did not answer in time; the outcome is unknown." : "The billing system did not answer in time.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw Fail(504, write ? "The billing system did not answer in time; the outcome is unknown." : "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw Fail(502, write ? "The billing system could not be reached; the outcome is unknown." : "The billing system could not be reached.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode is >= 200 and < 300 ? 502 : MapStatus((int)ex.StatusCode);
            throw Fail(status, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            var status = MapStatus((int)ex.StatusCode);
            var detail = status < 500 ? Describe(ex) : null;
            throw Fail(status, detail ?? (status < 500 ? "The billing system rejected the request." : "The billing system is unavailable."), ex);
        }
        catch (AuthSchemeException ex)
        {
            throw Fail(502, "The billing system is unavailable.", ex);
        }
    }

    // Our credentials / quota are not the caller's fault; an unmapped status is an unknown (5xx).
    private static int MapStatus(int status) => status switch
    {
        401 or 403 => 502,
        429 => 503,
        404 or 409 or 422 => status,
        >= 400 and < 500 => 502,
        _ => 502,
    };

    private static string? Describe(ApiException ex)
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

    private SubscriptionException Fail(int status, string message, Exception inner)
    {
        var correlation = inner is ApiException api ? $"{api.Method} {api.RequestUri?.AbsolutePath} -> {(int)api.StatusCode}" : inner.GetType().Name;
        if (status >= 500)
            _logger.LogError(inner, "Maxio call failed ({Detail}): {Message}", correlation, message);
        else
            _logger.LogWarning("Maxio refused the request ({Detail}): {Message}", correlation, message);
        return new SubscriptionException(status, message, inner);
    }
}
