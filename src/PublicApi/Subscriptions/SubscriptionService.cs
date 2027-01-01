using System;
using System.Collections.Generic;
using System.Linq;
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

/// <summary>Identity of the caller, resolved from the JWT before any shared provider call starts.</summary>
public sealed record SubscriptionCaller(string UserName, string Reference, string Email);

public interface ISubscriptionService
{
    Task<PagedResult<PlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(SubscriptionCaller caller, string planHandle);
    Task<PagedResult<SubscriptionDto>> ListMineAsync(SubscriptionCaller caller, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(SubscriptionCaller caller, int subscriptionId, string planHandle);
    Task<SubscriptionDto> CancelAsync(SubscriptionCaller caller, int subscriptionId);
}

/// <summary>
/// The only class that talks to Maxio. Maxio is the system of record: nothing is stored locally.
/// Every write runs through <see cref="InFlight"/>: overlapping identical requests share one provider
/// write; inside it the user's live state is read first and re-read after a drop/refusal.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly InFlight _inFlight;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, InFlight inFlight,
        IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _inFlight = inFlight;
        _settings = settings.Value;
        _logger = logger;
    }

    private TimeSpan Budget => TimeSpan.FromSeconds(_settings.CallBudgetSeconds);

    // ---------- public operations ----------

    public Task<PagedResult<PlanDto>> ListPlansAsync(CancellationToken ct) =>
        Read(async token =>
        {
            var (products, truncated, next) = await WalkPlans(token);
            return new PagedResult<PlanDto>
            {
                Items = products.Select(ToPlan).ToList(),
                Truncated = truncated,
                NextPage = next
            };
        }, ct);

    public Task<SubscriptionDto> SubscribeAsync(SubscriptionCaller caller, string planHandle) =>
        _inFlight.Share($"subscribe:{caller.UserName}:{planHandle}", () => Write(async ct =>
        {
            await RequireOfferedPlan(planHandle, ct);
            var customerId = await EnsureCustomer(caller);

            var held = await FindLive(customerId, planHandle, ct);
            if (held is not null)
            {
                _logger.LogInformation("Subscribe reused subscription {SubscriptionId} for customer {CustomerId}", held.Id, customerId);
                return ToDto(held);
            }

            try
            {
                var created = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = CollectionMethodFor(_settings.PaymentCollectionMethod)
                            }
                        }
                    }, NoRetry, ct);
                _logger.LogInformation("Subscribe created subscription {SubscriptionId} for customer {CustomerId}", created.Subscription?.Id, customerId);
                return ToDto(created.Subscription!);
            }
            catch (Exception ex) when (ex is SdkConnectionException or ApiException<CreateSubscriptionError>)
            {
                var landed = await FindLive(customerId, planHandle, ct);
                if (landed is not null)
                {
                    _logger.LogWarning("Subscribe reconciled after {Failure}: subscription {SubscriptionId}", ex.GetType().Name, landed.Id);
                    return ToDto(landed);
                }
                throw;
            }
        }));

    public Task<PagedResult<SubscriptionDto>> ListMineAsync(SubscriptionCaller caller, CancellationToken ct) =>
        Read(async token =>
        {
            var customerId = await FindCustomer(caller.Reference, token);
            if (customerId is null) return new PagedResult<SubscriptionDto>();
            var (subs, truncated, next) = await WalkSubscriptions(customerId.Value, token);
            return new PagedResult<SubscriptionDto>
            {
                Items = subs.Select(ToDto).ToList(),
                Truncated = truncated,
                NextPage = next
            };
        }, ct);

    public Task<SubscriptionDto> SwitchAsync(SubscriptionCaller caller, int subscriptionId, string planHandle) =>
        _inFlight.Share($"switch:{caller.UserName}:{subscriptionId}:{planHandle}", () => Write(async ct =>
        {
            await RequireOfferedPlan(planHandle, ct);
            var sub = await RequireOwned(caller, subscriptionId, ct);
            if (sub.Product?.Handle == planHandle && IsLive(sub.State)) return ToDto(sub);
            if (!IsLive(sub.State))
                throw new SubscriptionException(SubscriptionFailure.Refused, "The subscription is not active.");

            try
            {
                var moved = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, NoRetry, ct);
                _logger.LogInformation("Switch moved subscription {SubscriptionId} to plan {Plan}", subscriptionId, planHandle);
                return ToDto(moved.Subscription!);
            }
            catch (Exception ex) when (ex is SdkConnectionException or ApiException<MigrateSubscriptionProductError>)
            {
                var now = await RequireOwned(caller, subscriptionId, ct);
                if (now.Product?.Handle == planHandle)
                {
                    _logger.LogWarning("Switch reconciled after {Failure} for subscription {SubscriptionId}", ex.GetType().Name, subscriptionId);
                    return ToDto(now);
                }
                throw;
            }
        }));

    public Task<SubscriptionDto> CancelAsync(SubscriptionCaller caller, int subscriptionId) =>
        _inFlight.Share($"cancel:{caller.UserName}:{subscriptionId}", () => Write(async ct =>
        {
            var sub = await RequireOwned(caller, subscriptionId, ct);
            if (!IsLive(sub.State)) return ToDto(sub);

            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, ct);
                _logger.LogInformation("Cancel canceled subscription {SubscriptionId}", subscriptionId);
                return ToDto(canceled.Subscription!);
            }
            catch (Exception ex) when (ex is SdkConnectionException or ApiException<CancelSubscriptionError>)
            {
                var now = await RequireOwned(caller, subscriptionId, ct);
                if (!IsLive(now.State))
                {
                    _logger.LogWarning("Cancel reconciled after {Failure} for subscription {SubscriptionId}", ex.GetType().Name, subscriptionId);
                    return ToDto(now);
                }
                throw;
            }
        }));

    // ---------- customer ----------

    /// <summary>Find → create → on refusal/drop find again; shared per user.</summary>
    private Task<int> EnsureCustomer(SubscriptionCaller caller) =>
        _inFlight.Share($"customer:{caller.UserName}", async () =>
        {
            using var cts = new CancellationTokenSource(Budget);
            var ct = cts.Token;
            var existing = await FindCustomer(caller.Reference, ct);
            if (existing is not null) return existing.Value;

            var (first, last) = SplitName(caller.Email);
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
                                Reference = caller.Reference
                            }
                        }
                    }, NoRetry, ct);
                var id = created.Customer.Id;
                if (id is null) throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider returned an unreadable customer.");
                _logger.LogInformation("Created Maxio customer {CustomerId}", id);
                return id.Value;
            }
            catch (Exception ex) when (ex is SdkConnectionException or ApiException<CreateCustomerError>)
            {
                var found = await FindCustomer(caller.Reference, ct);
                if (found is not null) return found.Value;
                throw;
            }
        });

    private async Task<int?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private static (string First, string Last) SplitName(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        if (parts.Length == 0) return ("Shopper", "Shopper");
        return parts.Length == 1 ? (Cap(parts[0]), Cap(parts[0])) : (Cap(parts[0]), Cap(parts[^1]));
    }

    // ---------- reads ----------

    private async Task RequireOfferedPlan(string handle, CancellationToken ct)
    {
        var (products, truncated, _) = await WalkPlans(ct);
        if (products.Any(p => p.Handle == handle)) return;
        if (truncated)
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The plan list could not be read completely; try again.");
        throw new SubscriptionException(SubscriptionFailure.InvalidPlan, "That plan is not offered.");
    }

    private async Task<Subscription> RequireOwned(SubscriptionCaller caller, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomer(caller.Reference, ct)
            ?? throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
        var (subs, truncated, _) = await WalkSubscriptions(customerId, ct);
        var sub = subs.FirstOrDefault(s => s.Id == subscriptionId);
        if (sub is not null) return sub;
        if (truncated)
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The subscription list could not be read completely; try again.");
        throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    private async Task<Subscription?> FindLive(int customerId, string planHandle, CancellationToken ct)
    {
        var (subs, _, _) = await WalkSubscriptions(customerId, ct);
        return subs.FirstOrDefault(s => IsLive(s.State) && s.Product?.Handle == planHandle);
    }

    private async Task<(List<Product> Items, bool Truncated, int? Next)> WalkPlans(CancellationToken ct)
    {
        var items = new List<Product>();
        for (var page = 1; page <= _settings.MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = _settings.PageSize
                }, cancellationToken: ct);
            items.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt is null));
            if (batch.Count < _settings.PageSize) return (items, false, null);
        }
        return (items, true, _settings.MaxPages + 1);
    }

    private async Task<(List<Subscription> Items, bool Truncated, int? Next)> WalkSubscriptions(int customerId, CancellationToken ct)
    {
        var items = new List<Subscription>();
        for (var page = 1; page <= _settings.MaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = _settings.PageSize },
                cancellationToken: ct);
            items.AddRange(batch.Select(b => b.Subscription).Where(s => s is not null)!);
            if (batch.Count < _settings.PageSize) return (items, false, null);
        }
        return (items, true, _settings.MaxPages + 1);
    }

    // ---------- mapping ----------

    private static CollectionMethod? CollectionMethodFor(string value) =>
        CollectionMethod.TryGetKnownValue(value, out var m) ? m : null;

    private static bool IsLive(SubscriptionState? s) =>
        s is not null && s != SubscriptionState.Canceled && s != SubscriptionState.Expired && s != SubscriptionState.FailedToCreate;

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        Price = p.PriceInCents is null ? null : p.PriceInCents / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        Price = s.ProductPriceInCents is null ? null : s.ProductPriceInCents / 100m,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt
    };

    // ---------- boundary: budget + one failure ladder ----------

    /// <summary>A read: bounded by the budget and the caller's abort token.</summary>
    private async Task<T> Read<T>(Func<CancellationToken, Task<T>> call, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return await Guard(() => call(cts.Token), requestAborted);
    }

    /// <summary>A write: runs on the budget alone so a hang-up cannot cut it after the provider acted.</summary>
    private async Task<T> Write<T>(Func<CancellationToken, Task<T>> call)
    {
        using var cts = new CancellationTokenSource(Budget);
        return await Guard(() => call(cts.Token), CancellationToken.None);
    }

    private async Task<T> Guard<T>(Func<Task<T>> call, CancellationToken callerToken)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException<CreateCustomerError> ex) { throw Refusal(ex.StatusCode, "The billing provider refused the customer.", ex); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Refusal(ex.StatusCode, Errors(ex.Error.TryGetErrorListResponseModel(out var m) ? m : null, ex), ex); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Refusal(ex.StatusCode, Errors(ex.Error.TryGetErrorListResponseModel(out var m) ? m : null, ex), ex); }
        catch (ApiException<CancelSubscriptionError> ex) { throw Refusal(ex.StatusCode, $"HTTP {(int)ex.StatusCode}", ex); }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            _logger.LogError(ex, "Configured product family was not readable ({Status})", (int)ex.StatusCode);
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider is not available.", ex);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio answered {Status}", (int)ex.StatusCode);
            throw Refusal(ex.StatusCode, "The billing provider rejected the request.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Unreadable Maxio response (status {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            _logger.LogError(ex, "Maxio error (status {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider returned an unexpected response.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable or timed out");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider did not answer; the result is unknown, please check your subscriptions.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider is not available.", ex);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Call budget exhausted");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider did not answer in time.", ex);
        }
    }

    private static string Errors(ErrorListResponseModel? m, Exception ex) =>
        m is { Errors.Count: > 0 } ? string.Join("; ", m.Errors) : "The billing provider refused the request.";

    private SubscriptionException Refusal(System.Net.HttpStatusCode status, string message, Exception inner)
    {
        var code = (int)status;
        // 401/403/429/5xx are ours to fix (credentials, quota, provider) — not the caller's.
        if (code == 404) return new SubscriptionException(SubscriptionFailure.NotFound, "Not found.", inner);
        if (code is 401 or 403 or 429 or >= 500)
        {
            _logger.LogError("Maxio refused with {Status}", code);
            return new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider is not available.", inner);
        }
        _logger.LogWarning("Maxio refused with {Status}: {Message}", code, message);
        return new SubscriptionException(SubscriptionFailure.Refused, message, inner);
    }
}
