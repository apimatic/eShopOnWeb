using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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

public interface ISubscriptionService
{
    Task<SubscriptionPlansResult> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(Caller caller, string planHandle);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Caller caller, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(Caller caller, int subscriptionId, string planHandle);
    Task<SubscriptionDto> CancelAsync(Caller caller, int subscriptionId);
}

/// <summary>
/// Fronts the Maxio SDK. Maxio is the only store; every write is settled through <see cref="Converge"/>.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 25;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly ILogger<SubscriptionService> _logger;
    // Maxio allows a few concurrent calls per site; bound our outbound concurrency.
    private readonly SemaphoreSlim _gate = new(4, 4);

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Converge converge, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _logger = logger;
    }

    private TimeSpan Budget => TimeSpan.FromSeconds(_settings.CallBudgetSeconds);

    // ---- public operations -------------------------------------------------------------------

    public Task<SubscriptionPlansResult> ListPlansAsync(CancellationToken ct) =>
        Run(async token => await ReadPlansAsync(token), ct, linkCaller: true);

    public Task<SubscriptionDto> SubscribeAsync(Caller caller, string planHandle) =>
        Run(async ct =>
        {
            var plan = await RequirePlanAsync(planHandle, ct);

            var customerId = await EnsureCustomerAsync(caller, ct);

            var sub = await _converge.Once<Subscription>(
                $"sub:{caller.Reference}:{plan.Handle}",
                async t => (await ListCustomerSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => IsHeld(s) && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal)),
                async t =>
                {
                    var r = await Gated(() => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    // Plans do not require a payment method: bill by invoice instead of a card on file.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                }
                            }
                        }, cancellationToken: t), t);
                    return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, ct);

            _logger.LogInformation("Subscription {SubscriptionId} on plan {PlanHandle} active for caller", sub.Id, plan.Handle);
            return ToDto(sub);
        }, CancellationToken.None, linkCaller: false);

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Caller caller, CancellationToken ct) =>
        Run<IReadOnlyList<SubscriptionDto>>(async token =>
        {
            var customer = await FindCustomerAsync(caller.Reference, token);
            if (customer?.Id is not int customerId) return Array.Empty<SubscriptionDto>();
            var subs = await ListCustomerSubscriptionsAsync(customerId, token);
            return subs.Where(InFamily).Select(ToDto).ToList();
        }, ct, linkCaller: true);

    public Task<SubscriptionDto> SwitchAsync(Caller caller, int subscriptionId, string planHandle) =>
        Run(async ct =>
        {
            var plan = await RequirePlanAsync(planHandle, ct);
            var current = await RequireOwnedAsync(caller, subscriptionId, ct);
            if (!IsHandle(current, plan.Handle) && !IsMigratable(current))
                throw new SubscriptionException(409, "Subscription is not active and cannot be switched.");

            var result = await _converge.Once<Subscription>(
                $"switch:{subscriptionId}",
                async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s != null && IsHandle(s, plan.Handle) ? s : null;
                },
                async t =>
                {
                    var r = await Gated(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                            }
                        }, cancellationToken: t), t);
                    return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, ct);

            _logger.LogInformation("Subscription {SubscriptionId} switched to plan {PlanHandle}", subscriptionId, plan.Handle);
            return ToDto(result);
        }, CancellationToken.None, linkCaller: false);

    public Task<SubscriptionDto> CancelAsync(Caller caller, int subscriptionId) =>
        Run(async ct =>
        {
            await RequireOwnedAsync(caller, subscriptionId, ct);

            var result = await _converge.Once<Subscription>(
                $"cancel:{subscriptionId}",
                async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s != null && s.State == SubscriptionState.Canceled ? s : null;
                },
                async t =>
                {
                    var r = await Gated(() => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), t);
                    return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, ct);

            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            return ToDto(result);
        }, CancellationToken.None, linkCaller: false);

    // ---- building blocks ---------------------------------------------------------------------

    private async Task<SubscriptionPlansResult> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var items = await Gated(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = p,
                    PerPage = PageSize,
                }, cancellationToken: ct), ct);

            foreach (var item in items)
            {
                var prod = item.Product;
                if (prod.Handle is null || prod.ArchivedAt is not null) continue;
                plans.Add(ToPlan(prod));
            }

            if (items.Count < PageSize) { truncated = false; break; }
        }
        return new SubscriptionPlansResult(plans, truncated);
    }

    private async Task<PlanDto> RequirePlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");
        var result = await ReadPlansAsync(ct);
        var plan = result.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan != null) return plan;
        // An incomplete list cannot prove the handle is unknown: fail closed.
        if (result.Truncated) throw new SubscriptionException(503, "Plan catalog could not be fully read; try again later.");
        throw new SubscriptionException(400, $"Unknown plan handle '{planHandle}'.");
    }

    private async Task<int> EnsureCustomerAsync(Caller caller, CancellationToken ct)
    {
        var customer = await _converge.Once<Customer>(
            $"cust:{caller.Reference}",
            t => FindCustomerAsync(caller.Reference, t),
            async t =>
            {
                var r = await Gated(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = caller.FirstName,
                            LastName = caller.LastName,
                            Email = caller.Email,
                            Reference = caller.Reference,
                        }
                    }
                }, cancellationToken: t), t);
                return r.Customer;
            }, ct);
        return customer.Id ?? throw new SubscriptionException(502, "Billing provider returned a customer without an id.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Gated(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), ct);
            // The match must carry the key we sent.
            return string.Equals(r.Customer.Reference, reference, StringComparison.Ordinal) ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var r = await Gated(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct), ct);
        return r.Select(x => x.Subscription).Where(s => s != null).Select(s => s!).ToList();
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await Gated(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), ct);
            return r.Subscription;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>Subscription must exist, belong to the caller and sit in the configured family; otherwise 404.</summary>
    private async Task<Subscription> RequireOwnedAsync(Caller caller, int id, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        if (sub == null
            || !string.Equals(sub.Customer?.Reference, caller.Reference, StringComparison.Ordinal)
            || !InFamily(sub))
            throw new SubscriptionException(404, "Subscription not found.");
        return sub;
    }

    private bool InFamily(Subscription s) =>
        string.Equals(s.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal);

    private static bool IsHandle(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static bool IsHeld(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate && s.State != SubscriptionState.TrialEnded;

    private static bool IsMigratable(Subscription s) =>
        s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static PlanDto ToPlan(Product p)
    {
        var cents = p.PriceInCents ?? 0;
        return new PlanDto(p.Handle!, p.Name ?? p.Handle!, p.Description, cents, cents / 100m, p.Interval,
            p.IntervalUnit?.Value);
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.Product?.PriceInCents ?? s.ProductPriceInCents ?? 0;
        return new SubscriptionDto(
            s.Id ?? 0,
            s.State?.Value ?? "unknown",
            s.Product?.Handle ?? "",
            s.Product?.Name ?? s.Product?.Handle ?? "",
            cents, cents / 100m,
            s.Product?.Interval, s.Product?.IntervalUnit?.Value,
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            s.CurrentPeriodEndsAt,
            s.CanceledAt);
    }

    // ---- transport boundary ------------------------------------------------------------------

    private async Task<T> Gated<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await call(); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// One home for the total budget and for translating provider failures into caller-safe ones.
    /// Writes run on the budget alone so a caller hang-up never cuts a write Maxio may be carrying out.
    /// </summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> body, CancellationToken caller, bool linkCaller)
    {
        using var cts = linkCaller ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex)
        {
            _logger.LogError("Billing call exceeded its {Budget} budget", Budget);
            throw new SubscriptionException(504, "Billing provider did not answer in time.", ex);
        }
        catch (Exception ex)
        {
            throw Translate(ex);
        }
    }

    private SubscriptionException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = ErrorText(ex);
                if (status == 422)
                {
                    _logger.LogWarning("Maxio rejected request with 422: {Detail}", detail);
                    return new SubscriptionException(422, detail, ex);
                }
                if (status == 429)
                {
                    _logger.LogWarning("Maxio rate limited the request");
                    return new SubscriptionException(503, "Billing is temporarily unavailable.", ex);
                }
                _logger.LogError("Maxio call failed with HTTP {Status}: {Detail}", status, detail);
                return new SubscriptionException(502, "Billing provider error.", ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new SubscriptionException(504, "Billing provider did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new SubscriptionException(502, "Billing provider unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new SubscriptionException(502, "Billing provider credentials are not usable.", ex);
            default:
                _logger.LogError(ex, "Unexpected billing failure");
                return new SubscriptionException(500, "Unexpected billing failure.", ex);
        }
    }

    private static string ErrorText(Exception ex)
    {
        try
        {
            switch (ex)
            {
                case ApiException<MigrateSubscriptionProductError> m when m.Error.TryGetErrorListResponseModel(out var l1):
                    return string.Join("; ", l1.Errors);
                case ApiException<CreateSubscriptionError> c when c.Error.TryGetErrorListResponseModel(out var l2):
                    return string.Join("; ", l2.Errors);
                case ApiException<RawError> r:
                    return r.Error.ReadAsString();
                case ApiException<CreateCustomerError> or ApiException<CancelSubscriptionError>:
                    return "Billing provider rejected the request.";
            }
        }
        catch (Exception) { }
        return "Billing provider rejected the request.";
    }
}
