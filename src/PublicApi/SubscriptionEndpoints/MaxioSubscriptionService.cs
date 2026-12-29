using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>The eShopOnWeb shopper a request is made for (resolved from the JWT, never from the body).</summary>
public record Subscriber(string Id, string Email);

/// <summary>
/// Fronts every Maxio call. Maxio is the system of record: nothing is persisted locally.
/// Reads keep the SDK's retries; every write is sent exactly once.
/// </summary>
public class MaxioSubscriptionService
{
    private const int PLANS_PER_PAGE = 200;
    private const int MAX_PLAN_PAGES = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    // Every write passes this: the SDK must never resend it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private static readonly string[] EndedStates = { "canceled", "expired", "failed_to_create", "trial_ended" };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _familyHandle;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    // Fixed set of locks picked by hash of the shopper: repeat writes take turns, nothing is kept per user.
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _familyHandle = settings.Value.ProductFamilyHandle!;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<(List<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken requestAborted)
    {
        return await Read(async ct => await LoadPlansAsync(ct), requestAborted);
    }

    private async Task<(List<PlanDto>, bool)> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MAX_PLAN_PAGES; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_familyHandle}",
                    Page = page,
                    PerPage = PLANS_PER_PAGE,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name ?? p.Handle,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }
            if (items.Count < PLANS_PER_PAGE) return (plans, false);
        }
        return (plans, true);
    }

    private async Task EnsureOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "planHandle is required.");
        var (plans, truncated) = await LoadPlansAsync(ct);
        if (plans.Any(p => p.Handle == handle)) return;
        if (truncated)
            throw new SubscriptionException(502, "The plan catalog is too large to verify the requested plan right now.");
        throw new SubscriptionException(400, $"Plan '{handle}' is not offered.");
    }

    // ---------------------------------------------------------------- reads

    public async Task<List<SubscriptionDto>> ListMineAsync(Subscriber who, CancellationToken requestAborted)
    {
        return await Read(async ct =>
        {
            var customer = await FindCustomerAsync(who, ct);
            if (customer?.Id is null) return new List<SubscriptionDto>();
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: ct);
            return subs.Select(s => s.Subscription).Where(s => s is not null).Select(s => ToDto(s!)).ToList();
        }, requestAborted);
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<(SubscriptionDto Subscription, bool AlreadyApplied)> SubscribeAsync(
        Subscriber who, string? planHandle, CancellationToken requestAborted)
    {
        return await Turn(who.Id, async () =>
        {
            // Read phase: bounded by the caller's abort token too (nothing written yet).
            using var readCts = Budget(requestAborted);
            var ct = readCts.Token;

            await Translate(() => EnsureOfferedAsync(planHandle, ct), write: false);

            var customerId = await Translate(async () =>
            {
                var existing = await FindCustomerAsync(who, ct);
                return existing?.Id;
            }, write: false);

            if (customerId is not null)
            {
                var live = await Translate(async () => await LiveOnPlanAsync(customerId.Value, planHandle!, ct), write: false);
                if (live is not null)
                {
                    _logger.LogInformation("Subscribe: user {User} already holds subscription {Sub} on {Plan}", who.Id, live.SubscriptionId, planHandle);
                    return (live, true);
                }
            }

            // Writes run on the call budget alone: a hang-up never cuts a write after Maxio may have acted.
            using var writeCts = Budget(CancellationToken.None);
            var wct = writeCts.Token;

            if (customerId is null)
            {
                customerId = await Translate(() => CreateCustomerAsync(who, wct), write: true);
                _logger.LogInformation("Subscribe: created Maxio customer {Customer} for user {User}", customerId, who.Id);
            }

            var created = await Translate(async () =>
            {
                try
                {
                    return await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // Plans need no card: bill by invoice (remittance) instead of charging a stored payment method.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    }, requestOptions: SendOnce, cancellationToken: wct);
                }
                catch (ApiException<CreateSubscriptionError> ex)
                {
                    throw Refusal(ex.StatusCode, ex.Error.Match(
                        onErrorListResponseModel: m => string.Join("; ", m.Errors),
                        otherwise: _ => "Maxio refused the subscription."));
                }
            }, write: true);

            var dto = ToDto(created.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription; the outcome is unknown."));
            _logger.LogInformation("Subscribe: user {User} -> subscription {Sub} on {Plan} ({State})", who.Id, dto.SubscriptionId, planHandle, dto.State);
            return (dto, false);
        }, requestAborted);
    }

    private async Task<int?> CreateCustomerAsync(Subscriber who, CancellationToken ct)
    {
        var local = who.Email.Contains('@') ? who.Email[..who.Email.IndexOf('@')] : who.Email;
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = local,
                        LastName = "(eShopOnWeb)",
                        Email = who.Email,
                        Reference = who.Id,
                    },
                },
            }, requestOptions: SendOnce, cancellationToken: ct);
            return created.Customer.Id ?? throw new SubscriptionException(502, "Maxio returned no customer id; the outcome is unknown.");
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw Refusal(ex.StatusCode, ex.Error.Match(
                onCustomerErrorResponseModel: _ => "Maxio rejected the customer details.",
                otherwise: _ => "Maxio refused to create the customer."));
        }
    }

    // ---------------------------------------------------------------- switch / cancel

    public async Task<(SubscriptionDto Subscription, bool AlreadyApplied)> SwitchAsync(
        Subscriber who, int subscriptionId, string? planHandle, CancellationToken requestAborted)
    {
        return await Turn(who.Id, async () =>
        {
            using var readCts = Budget(requestAborted);
            var ct = readCts.Token;

            await Translate(() => EnsureOfferedAsync(planHandle, ct), write: false);
            var owned = await Translate(() => OwnedAsync(who, subscriptionId, ct), write: false);

            if (owned.Product?.Handle == planHandle && IsLive(owned))
                return (ToDto(owned), true);

            using var writeCts = Budget(CancellationToken.None);
            var response = await Translate(async () =>
            {
                try
                {
                    return await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, requestOptions: SendOnce, cancellationToken: writeCts.Token);
                }
                catch (ApiException<MigrateSubscriptionProductError> ex)
                {
                    throw Refusal(ex.StatusCode, ex.Error.Match(
                        onErrorListResponseModel: m => string.Join("; ", m.Errors),
                        otherwise: _ => "Maxio refused the plan change."));
                }
            }, write: true);

            var dto = ToDto(response.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription; the outcome is unknown."));
            _logger.LogInformation("Switch: user {User} subscription {Sub} -> {Plan}", who.Id, subscriptionId, planHandle);
            return (dto, false);
        }, requestAborted);
    }

    public async Task<(SubscriptionDto Subscription, bool AlreadyApplied)> CancelAsync(
        Subscriber who, int subscriptionId, CancellationToken requestAborted)
    {
        return await Turn(who.Id, async () =>
        {
            using var readCts = Budget(requestAborted);
            var owned = await Translate(() => OwnedAsync(who, subscriptionId, readCts.Token), write: false);

            if (owned.State == SubscriptionState.Canceled)
                return (ToDto(owned), true);

            using var writeCts = Budget(CancellationToken.None);
            var response = await Translate(async () =>
            {
                try
                {
                    // No Body: an immediate cancel.
                    return await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        requestOptions: SendOnce, cancellationToken: writeCts.Token);
                }
                catch (ApiException<CancelSubscriptionError> ex)
                {
                    throw Refusal(ex.StatusCode, ex.Error.Match(
                        onCancelSubscriptionErrorResponse: DescribeCancel,
                        onNoContent: _ => "Subscription not found.",
                        otherwise: _ => "Maxio refused the cancellation."));
                }
            }, write: true);

            var dto = ToDto(response.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription; the outcome is unknown."));
            _logger.LogInformation("Cancel: user {User} subscription {Sub} -> {State}", who.Id, subscriptionId, dto.State);
            return (dto, false);
        }, requestAborted);
    }

    private static string DescribeCancel(MaxioAdvancedBilling.Models.AnyOf.CancelSubscriptionErrorResponse r)
    {
        if (r.TryGetErrorListResponseModel(out var list)) return string.Join("; ", list.Errors);
        if (r.TryGetSingleErrorResponseModel(out var single)) return single.Error;
        return "Maxio refused the cancellation.";
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Finds the caller's customer by reference. Only a 404 means "none"; anything else is a failure.</summary>
    private async Task<Customer?> FindCustomerAsync(Subscriber who, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = who.Id }, cancellationToken: ct);
            return found.Customer.Reference == who.Id ? found.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<SubscriptionDto?> LiveOnPlanAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        var match = subs.Select(s => s.Subscription)
            .FirstOrDefault(s => s is not null && s.Product?.Handle == planHandle && IsLive(s));
        return match is null ? null : ToDto(match);
    }

    /// <summary>The subscription must be in the caller's own customer's list, else 404 (existence of others is not revealed).</summary>
    private async Task<Subscription> OwnedAsync(Subscriber who, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(who, ct);
        if (customer?.Id is not null)
        {
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: ct);
            var hit = subs.Select(s => s.Subscription).FirstOrDefault(s => s?.Id == subscriptionId);
            if (hit is not null) return hit;
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    private static bool IsLive(Subscription s) =>
        s.State is null || !EndedStates.Contains(s.State.Value);

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
    };

    private static SubscriptionException Refusal(HttpStatusCode status, string message)
    {
        var code = (int)status;
        // Our credentials / our quota are not the caller's fault.
        if (code is 401 or 403) return new SubscriptionException(502, "Billing provider unavailable.");
        if (code == 429) return new SubscriptionException(503, "Billing provider temporarily unavailable.");
        if (code is >= 400 and < 500) return new SubscriptionException(code, message);
        return new SubscriptionException(502, "The billing provider failed; the outcome is unknown.");
    }

    private async Task<T> Read<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = Budget(requestAborted);
        return await Translate(() => work(cts.Token), write: false);
    }

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private async Task<T> Turn<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    /// <summary>One catch ladder for every SDK call: distinct failures stay distinct, nothing internal leaks.</summary>
    private async Task<T> Translate<T>(Func<Task<T>> call, bool write)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", (int)ex.StatusCode);
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            throw new SubscriptionException(502, write || ok
                ? "The billing provider returned an unreadable response; the outcome is unknown."
                : "The billing provider rejected the request.", ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}", (int)ex.StatusCode, ex.Method, ex.RequestUri);
            throw Refusal(ex.StatusCode, "The billing provider rejected the request.");
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new SubscriptionException(504, write
                ? "The billing provider did not answer in time; the outcome is unknown."
                : "The billing provider did not answer in time.", ex);
        }
        catch (OperationCanceledException) when (write)
        {
            // The write ran on the call budget alone, so this is the budget expiring: outcome unknown.
            throw new SubscriptionException(504, "The billing provider did not answer in time; the outcome is unknown.");
        }
        catch (OperationCanceledException)
        {
            throw new SubscriptionException(504, "The billing provider did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(502, write
                ? "The billing provider could not be reached; the outcome is unknown."
                : "The billing provider could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new SubscriptionException(502, "Billing provider unavailable.", ex);
        }
    }

    private Task Translate(Func<Task> call, bool write) =>
        Translate<bool>(async () => { await call(); return true; }, write);
}
