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
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Maxio = MaxioAdvancedBilling.Models;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscription use cases on top of Maxio Advanced Billing (system of record).
/// Maxio's write records carry no idempotency key, so every write is settled by reading provider state:
/// before the write (does the user already hold it?) and again after a refusal or an unknown outcome.
/// Writes are sent with SDK retries off (<c>MaxRetries = 0</c>): at most one write reaches Maxio per attempt.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 50;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // Fixed-size lock stripes (no per-user state is kept): serialise concurrent requests of the same user in-process.
    private static readonly SemaphoreSlim[] Stripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly TimeSpan _budget;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger, TimeSpan? budget = null)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
        _budget = budget ?? TimeSpan.FromSeconds(45);
    }

    // ---------------------------------------------------------------- plans

    public async Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(_budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        try
        {
            return await LoadPlansAsync(linked.Token);
        }
        catch (Exception ex) when (ex is not SubscriptionException)
        {
            throw Translate(ex, "list plans", ct, budget);
        }
    }

    private async Task<IReadOnlyList<PlanDto>> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new Req.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                },
                cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null)
                    continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (items.Count < PlanPageSize)
                return plans;
        }

        // Never hand out a silently truncated catalogue (it also feeds the membership check).
        throw new SubscriptionException(HttpStatusCode.BadGateway, "The plan catalogue is too large to be read completely.");
    }

    // ---------------------------------------------------------------- reads

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Subscriber subscriber, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(_budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        try
        {
            var customerId = await FindCustomerIdAsync(subscriber, linked.Token);
            if (customerId is null)
                return Array.Empty<SubscriptionDto>();
            var subs = await LoadSubscriptionsAsync(customerId.Value, linked.Token);
            return subs.Select(ToDto).ToList();
        }
        catch (Exception ex) when (ex is not SubscriptionException)
        {
            throw Translate(ex, "list subscriptions", ct, budget);
        }
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "planHandle is required.");

        using var budget = new CancellationTokenSource(_budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var gate = Stripes[(uint)subscriber.Reference.GetHashCode() % (uint)Stripes.Length];
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            await EnsureOfferedAsync(planHandle, linked.Token);

            var customerId = await EnsureCustomerAsync(subscriber, linked.Token, budget.Token);

            // Does the user already hold this plan?  Then this request is a repeat: answer with it, write nothing.
            var before = await LoadSubscriptionsAsync(customerId, linked.Token);
            var held = before.FirstOrDefault(s => IsLive(s) && HasPlan(s, planHandle));
            if (held is not null)
                return ToDto(held);
            var knownIds = before.Where(s => s.Id.HasValue).Select(s => s.Id!.Value).ToHashSet();

            _logger.LogInformation("Subscribing customer {CustomerId} to plan {Plan}", customerId, planHandle);
            return await WriteAsync("subscribe",
                async () =>
                {
                    try
                    {
                        var created = await _client.Subscriptions.CreateSubscription(
                            new Req.Subscriptions.CreateSubscriptionOperationRequest
                            {
                                Body = new Maxio.CreateSubscriptionRequest
                                {
                                    Subscription = new Maxio.CreateSubscription
                                    {
                                        ProductHandle = planHandle,
                                        CustomerId = customerId,
                                        // Invoice-based collection: no card capture, so a subscription needs no payment method.
                                        PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                                    }
                                }
                            },
                            NoRetry, budget.Token);
                        return created.Subscription;
                    }
                    catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var m))
                    {
                        throw new ProviderRejectionException(ex.StatusCode, string.Join("; ", m.Errors), ex);
                    }
                },
                async rt =>
                {
                    // Settling read: a live subscription to the plan that did not exist before the write.
                    var after = await LoadSubscriptionsAsync(customerId, rt);
                    return after.FirstOrDefault(s => IsLive(s) && HasPlan(s, planHandle)
                                                     && !(s.Id.HasValue && knownIds.Contains(s.Id.Value)));
                },
                ct, budget, linked.Token);
        }
        catch (Exception ex) when (ex is not SubscriptionException)
        {
            throw Translate(ex, "subscribe", ct, budget);
        }
        finally
        {
            gate.Release();
        }
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(Subscriber subscriber, int subscriptionId, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "planHandle is required.");

        using var budget = new CancellationTokenSource(_budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var gate = Stripes[(uint)subscriber.Reference.GetHashCode() % (uint)Stripes.Length];
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            await EnsureOfferedAsync(planHandle, linked.Token);
            var (customerId, current) = await FindOwnedAsync(subscriber, subscriptionId, linked.Token);

            if (HasPlan(current, planHandle))
                return ToDto(current);   // already on the target plan: the repeat of an earlier switch
            if (!IsLive(current))
                throw new SubscriptionException(HttpStatusCode.Conflict, "The subscription is no longer active and cannot be switched.");

            _logger.LogInformation("Switching subscription {SubscriptionId} to plan {Plan}", subscriptionId, planHandle);
            return await WriteAsync("switch",
                async () =>
                {
                    try
                    {
                        var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = subscriptionId,
                                Body = new Maxio.SubscriptionProductMigrationRequest
                                {
                                    Migration = new Maxio.SubscriptionProductMigration { ProductHandle = planHandle }
                                }
                            },
                            NoRetry, budget.Token);
                        return migrated.Subscription;
                    }
                    catch (ApiException<MigrateSubscriptionProductError> ex) when (ex.Error.TryGetErrorListResponseModel(out var m))
                    {
                        throw new ProviderRejectionException(ex.StatusCode, string.Join("; ", m.Errors), ex);
                    }
                },
                async rt =>
                {
                    var after = await LoadSubscriptionsAsync(customerId, rt);
                    return after.FirstOrDefault(s => s.Id == subscriptionId && HasPlan(s, planHandle));
                },
                ct, budget, linked.Token);
        }
        catch (Exception ex) when (ex is not SubscriptionException)
        {
            throw Translate(ex, "switch", ct, budget);
        }
        finally
        {
            gate.Release();
        }
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(_budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var gate = Stripes[(uint)subscriber.Reference.GetHashCode() % (uint)Stripes.Length];
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var (customerId, current) = await FindOwnedAsync(subscriber, subscriptionId, linked.Token);
            if (!IsLive(current))
                return ToDto(current);   // already ended: the repeat of an earlier cancel

            _logger.LogInformation("Cancelling subscription {SubscriptionId}", subscriptionId);
            return await WriteAsync("cancel",
                async () =>
                {
                    try
                    {
                        // No body: cancelled immediately.
                        var cancelled = await _client.SubscriptionStatus.CancelSubscription(
                            new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                            NoRetry, budget.Token);
                        return cancelled.Subscription;
                    }
                    catch (ApiException<CancelSubscriptionError> ex)
                    {
                        throw new ProviderRejectionException(ex.StatusCode, null, ex);
                    }
                },
                async rt =>
                {
                    var after = await LoadSubscriptionsAsync(customerId, rt);
                    return after.FirstOrDefault(s => s.Id == subscriptionId && !IsLive(s));
                },
                ct, budget, linked.Token);
        }
        catch (Exception ex) when (ex is not SubscriptionException)
        {
            throw Translate(ex, "cancel", ct, budget);
        }
        finally
        {
            gate.Release();
        }
    }

    // ---------------------------------------------------------------- shared

    /// <summary>
    /// Runs a provider write; on a refusal or an unknown outcome (dropped connection, timeout, 5xx, unreadable body)
    /// runs the settling read. If it proves the write landed that is the success, else the caller gets a clean error.
    /// </summary>
    private async Task<SubscriptionDto> WriteAsync(string operation, Func<Task<Maxio.Subscription?>> write,
        Func<CancellationToken, Task<Maxio.Subscription?>> settle, CancellationToken callerCt,
        CancellationTokenSource budget, CancellationToken readToken)
    {
        try
        {
            var result = await write();
            if (result is not null)
                return ToDto(result);
            throw new InvalidOperationException("The provider returned an empty subscription.");
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not AuthSchemeException
                                   && !(ex is OperationCanceledException && callerCt.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Write '{Operation}' did not return a usable success; settling against provider state", operation);
            Maxio.Subscription? landed = null;
            try
            {
                landed = await settle(readToken);
            }
            catch (Exception readEx)
            {
                _logger.LogWarning(readEx, "Settling read for '{Operation}' failed", operation);
            }

            if (landed is not null)
            {
                _logger.LogWarning("Write '{Operation}' had landed at the provider; answering with its state", operation);
                return ToDto(landed);
            }

            throw Translate(ex, operation, callerCt, budget);
        }
    }

    private async Task EnsureOfferedAsync(string planHandle, CancellationToken ct)
    {
        var plans = await LoadPlansAsync(ct);
        if (!plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            throw new SubscriptionException(HttpStatusCode.BadRequest, $"'{planHandle}' is not an available plan.");
    }

    private async Task<(int CustomerId, Maxio.Subscription Subscription)> FindOwnedAsync(
        Subscriber subscriber, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(subscriber, ct);
        if (customerId is null)
            throw new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
        var subs = await LoadSubscriptionsAsync(customerId.Value, ct);
        var found = subs.FirstOrDefault(s => s.Id == subscriptionId);
        if (found is null)
            throw new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
        return (customerId.Value, found);
    }

    private async Task<int?> FindCustomerIdAsync(Subscriber subscriber, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = subscriber.Reference },
                cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;   // only a 404 means "no customer"; every other failure propagates
        }
    }

    private async Task<int> EnsureCustomerAsync(Subscriber subscriber, CancellationToken readToken, CancellationToken writeToken)
    {
        var existing = await FindCustomerIdAsync(subscriber, readToken);
        if (existing is not null)
            return existing.Value;

        var local = subscriber.Email.Split('@')[0];
        try
        {
            _logger.LogInformation("Creating Maxio customer for a new subscriber");
            var created = await _client.Customers.CreateCustomer(
                new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new Maxio.CreateCustomerRequest
                    {
                        Customer = new Maxio.CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(subscriber.DisplayName) ? local : subscriber.DisplayName!,
                            LastName = "eShopOnWeb",
                            Email = subscriber.Email,
                            Reference = subscriber.Reference,
                        }
                    }
                },
                NoRetry, writeToken);
            if (created.Customer.Id is int id)
                return id;
            throw new InvalidOperationException("The provider returned a customer without an id.");
        }
        catch (Exception ex) when (ex is not AuthSchemeException && !readToken.IsCancellationRequested)
        {
            // Refusal (e.g. a duplicate reference) or unknown outcome: the customer may exist now.
            _logger.LogWarning(ex, "CreateCustomer did not return a usable success; re-reading by reference");
            try
            {
                var again = await FindCustomerIdAsync(subscriber, readToken);
                if (again is not null)
                    return again.Value;
            }
            catch (Exception readEx)
            {
                _logger.LogWarning(readEx, "Customer re-read failed");
            }
            throw;
        }
    }

    private async Task<List<Maxio.Subscription>> LoadSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        var family = _settings.ProductFamilyHandle;
        return list
            .Select(r => r.Subscription)
            .Where(s => s is not null)
            .Where(s =>
            {
                var handle = s!.Product?.ProductFamily?.Handle;
                return handle is null || string.Equals(handle, family, StringComparison.Ordinal);
            })
            .Select(s => s!)
            .ToList();
    }

    private static bool IsLive(Maxio.Subscription s)
    {
        var state = s.State;
        return state is not null
               && state != SubscriptionState.Canceled
               && state != SubscriptionState.Expired
               && state != SubscriptionState.FailedToCreate
               && state != SubscriptionState.TrialEnded;
    }

    private static bool HasPlan(Maxio.Subscription s, string handle)
        => string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static SubscriptionDto ToDto(Maxio.Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents) is long c ? c / 100m : null,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>One mapping from failure kind to a caller-safe outcome, used by every call.</summary>
    private SubscriptionException Translate(Exception ex, string operation, CancellationToken callerCt, CancellationTokenSource budget)
    {
        if (ex is SubscriptionException se)
            return se;
        if (ex is OperationCanceledException && callerCt.IsCancellationRequested)
            throw ex; // the caller hung up: not a provider failure

        var (status, message) = ex switch
        {
            ProviderRejectionException r => ClassifyStatus(r.StatusCode, r.Detail),
            ApiException<RawError> a => ClassifyStatus(a.StatusCode, null),
            ApiException a => ClassifyStatus(a.StatusCode, null), // incl. ResponseDeserializationException
            SdkTimeoutException => (HttpStatusCode.GatewayTimeout, "The billing provider did not answer in time."),
            SdkConnectionException => (HttpStatusCode.ServiceUnavailable, "The billing provider is unreachable."),
            OperationCanceledException => (HttpStatusCode.GatewayTimeout, "The billing provider did not answer in time."),
            AuthSchemeException => (HttpStatusCode.BadGateway, "The billing provider is not available."),
            _ => (HttpStatusCode.BadGateway, "The billing provider returned an unexpected result."),
        };

        if ((int)status >= 500)
            _logger.LogError(ex, "Maxio operation '{Operation}' failed -> {Status}", operation, (int)status);
        else
            _logger.LogWarning(ex, "Maxio operation '{Operation}' refused -> {Status}", operation, (int)status);
        return new SubscriptionException(status, message, ex);
    }

    private static (HttpStatusCode, string) ClassifyStatus(HttpStatusCode code, string? detail)
    {
        var n = (int)code;
        return n switch
        {
            404 => (HttpStatusCode.NotFound, "Not found at the billing provider."),
            422 or 400 => (HttpStatusCode.UnprocessableEntity, string.IsNullOrWhiteSpace(detail) ? "The billing provider rejected the request." : detail!),
            409 => (HttpStatusCode.Conflict, "The request conflicts with the current subscription state."),
            // our credentials / our quota are not the caller's fault
            401 or 403 => (HttpStatusCode.BadGateway, "The billing provider is not available."),
            429 => (HttpStatusCode.ServiceUnavailable, "The billing provider is busy, try again shortly."),
            504 => (HttpStatusCode.GatewayTimeout, "The billing provider did not answer in time."),
            503 => (HttpStatusCode.ServiceUnavailable, "The billing provider is temporarily unavailable."),
            _ => (HttpStatusCode.BadGateway, "The billing provider failed to process the request."),
        };
    }
}
