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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The single place that talks to Maxio Advanced Billing. Maxio is the system of record; nothing is stored locally.
/// Every failure leaves here as a <see cref="MaxioGatewayException"/> with a caller-safe message.
/// </summary>
public interface IMaxioSubscriptionGateway
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionOutcome> SubscribeAsync(string userName, string email, string? planHandle, string correlationId);
    Task<SubscriptionOutcome> SwitchAsync(string userName, int subscriptionId, string planHandle, string correlationId);
    Task<SubscriptionOutcome> CancelAsync(string userName, int subscriptionId, string correlationId);
}

public sealed class MaxioSubscriptionGateway : IMaxioSubscriptionGateway
{
    /// <summary>Plan subscribed to when the caller names none.</summary>
    public const string DefaultPlanHandle = "eshop-pro";

    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 5;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    // Writes are sent exactly once by the SDK; a repeat is answered by a read, never a second send.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionGateway> _logger;

    // Fixed set of locks picked by the caller's identity hash: two copies of the same user's write take turns.
    // In-process only (single-instance deployment).
    private readonly SemaphoreSlim[] _turns = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioSubscriptionGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- reads

    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return await ReadPlansAsync(cts.Token);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        var customerId = await FindCustomerIdAsync(userName, cts.Token);
        if (customerId is null) return Array.Empty<SubscriptionDto>(); // never creates a customer on a read
        return await ReadSubscriptionsAsync(customerId.Value, cts.Token);
    }

    // ---------------------------------------------------------------- writes

    public Task<SubscriptionOutcome> SubscribeAsync(string userName, string email, string? planHandle, string correlationId)
        => TakeTurnAsync(userName, async ct =>
        {
            var handle = string.IsNullOrWhiteSpace(planHandle) ? DefaultPlanHandle : planHandle.Trim();
            await RequirePlanAsync(handle, ct);

            var customerId = await EnsureCustomerAsync(userName, email, ct);

            var existing = (await ReadSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => IsHeldOn(s, handle));
            if (existing is not null)
            {
                Log(correlationId, "subscribe", customerId, existing.SubscriptionId, handle, "repeat-matched");
                return new SubscriptionOutcome(existing, false);
            }

            try
            {
                var response = await Call(() => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            // Invoice-billed: the app captures no card, and Maxio refuses an automatic-collection signup with no payment method on file.
                            Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customerId, PaymentCollectionMethod = CollectionMethod.Remittance },
                        },
                    }, SendOnce, ct), write: true);

                var dto = Map(response.Subscription) ?? throw Unreadable();
                if (dto.State != SubscriptionState.Active.Value)
                    _logger.LogWarning("Subscribe {Correlation}: subscription {Id} is in state {State}, not active", correlationId, dto.SubscriptionId, dto.State);
                Log(correlationId, "subscribe", customerId, dto.SubscriptionId, handle, "created");
                return new SubscriptionOutcome(dto, true);
            }
            catch (MaxioGatewayException ex) when (ex.OutcomeUnknown)
            {
                var found = (await ReadSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => IsHeldOn(s, handle));
                if (found is null) throw;
                Log(correlationId, "subscribe", customerId, found.SubscriptionId, handle, "reconciled");
                return new SubscriptionOutcome(found, true);
            }
        });

    public Task<SubscriptionOutcome> SwitchAsync(string userName, int subscriptionId, string planHandle, string correlationId)
        => TakeTurnAsync(userName, async ct =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new MaxioGatewayException(HttpStatusCode.BadRequest, "A plan handle is required.");
            var handle = planHandle.Trim();
            await RequirePlanAsync(handle, ct);

            var (customerId, current) = await RequireOwnedAsync(userName, subscriptionId, ct);

            if (current.PlanHandle == handle && IsActiveOrTrialing(current))
            {
                Log(correlationId, "switch", customerId, subscriptionId, handle, "repeat-matched");
                return new SubscriptionOutcome(current, false);
            }
            if (!IsActiveOrTrialing(current))
                throw new MaxioGatewayException(HttpStatusCode.Conflict, $"The subscription is {current.State} and cannot be switched.");

            try
            {
                var response = await Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            // false: the billing period restarts on the new plan; no proration.
                            Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = false },
                        },
                    }, SendOnce, ct), write: true);
                var dto = Map(response.Subscription) ?? throw Unreadable();
                Log(correlationId, "switch", customerId, subscriptionId, handle, "migrated");
                return new SubscriptionOutcome(dto, true);
            }
            catch (MaxioGatewayException ex) when (ex.OutcomeUnknown)
            {
                var found = await ReadOwnedAsync(subscriptionId, ct);
                if (found is null || found.PlanHandle != handle || !IsActiveOrTrialing(found)) throw;
                Log(correlationId, "switch", customerId, subscriptionId, handle, "reconciled");
                return new SubscriptionOutcome(found, true);
            }
        });

    public Task<SubscriptionOutcome> CancelAsync(string userName, int subscriptionId, string correlationId)
        => TakeTurnAsync(userName, async ct =>
        {
            var (customerId, current) = await RequireOwnedAsync(userName, subscriptionId, ct);
            if (current.State == SubscriptionState.Canceled.Value)
            {
                Log(correlationId, "cancel", customerId, subscriptionId, current.PlanHandle, "repeat-matched");
                return new SubscriptionOutcome(current, false);
            }

            try
            {
                // No Body: cancel immediately.
                var response = await Call(() => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, ct), write: true);
                var dto = Map(response.Subscription) ?? throw Unreadable();
                Log(correlationId, "cancel", customerId, subscriptionId, current.PlanHandle, "canceled");
                return new SubscriptionOutcome(dto, true);
            }
            catch (MaxioGatewayException ex) when (ex.OutcomeUnknown)
            {
                var found = await ReadOwnedAsync(subscriptionId, ct);
                if (found?.State != SubscriptionState.Canceled.Value) throw;
                Log(correlationId, "cancel", customerId, subscriptionId, current.PlanHandle, "reconciled");
                return new SubscriptionOutcome(found, true);
            }
        });

    // ---------------------------------------------------------------- building blocks

    private async Task<T> TakeTurnAsync<T>(string userName, Func<CancellationToken, Task<T>> work)
    {
        var gate = _turns[(uint)StringComparer.Ordinal.GetHashCode(userName) % (uint)_turns.Length];
        // A write runs on the budget alone: a client hang-up must never cut a write after Maxio may have acted.
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            await gate.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new MaxioGatewayException(HttpStatusCode.ServiceUnavailable, "The billing service is busy. Try again.");
        }
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new MaxioGatewayException(HttpStatusCode.GatewayTimeout, "The billing service did not answer in time.", outcomeUnknown: true);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<PlanList> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var complete = true;
        for (var page = 1; ; page++)
        {
            var products = await Call(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlansPerPage,
                }, cancellationToken: ct), write: false);

            foreach (var p in products.Select(r => r.Product))
            {
                if (p.Handle is null || p.ArchivedAt is not null) continue;
                if (p.RequireCreditCard == true) continue; // this app collects no card: such a plan cannot be subscribed to
                plans.Add(new PlanDto(p.Handle, p.Name, p.PriceInCents ?? 0, (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value));
            }

            if (products.Count < PlansPerPage) break;
            if (page >= MaxPlanPages)
            {
                complete = false;
                _logger.LogWarning("Plan list hit the {Cap}-page cap; the result is partial", MaxPlanPages);
                break;
            }
        }
        return new PlanList(plans, complete);
    }

    private async Task RequirePlanAsync(string handle, CancellationToken ct)
    {
        var list = await ReadPlansAsync(ct);
        if (list.Plans.Any(p => p.Handle == handle)) return;
        if (!list.IsComplete)
            throw new MaxioGatewayException(HttpStatusCode.ServiceUnavailable, "The plan catalog could not be fully read. Try again later.");
        throw new MaxioGatewayException(HttpStatusCode.BadRequest, $"Plan '{handle}' is not available.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Call(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), write: false);
            return response.Customer.Reference == reference ? response.Customer.Id : null;
        }
        catch (MaxioGatewayException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null; // only a real 404 means "no such customer"; any other failure propagates
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, string email, CancellationToken ct)
    {
        var id = await FindCustomerIdAsync(userName, ct);
        if (id is not null) return id.Value;

        var (first, last) = SplitName(userName, email);
        try
        {
            var created = await Call(() => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = userName },
                    },
                }, SendOnce, ct), write: true);
            return created.Customer.Id ?? throw Unreadable();
        }
        catch (MaxioGatewayException ex) when (ex.OutcomeUnknown || ex.Status == HttpStatusCode.UnprocessableEntity)
        {
            // Unknown outcome, or "reference already taken": the reference is the key, so read it back.
            id = await FindCustomerIdAsync(userName, ct);
            if (id is null) throw;
            return id.Value;
        }
    }

    private async Task<IReadOnlyList<SubscriptionDto>> ReadSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var rows = await Call(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct), write: false);
        var result = new List<SubscriptionDto>();
        foreach (var row in rows)
        {
            var dto = Map(row.Subscription);
            if (dto is null) { _logger.LogWarning("Skipping a malformed subscription row for customer {Customer}", customerId); continue; }
            result.Add(dto);
        }
        return result;
    }

    private async Task<(int CustomerId, SubscriptionDto Subscription)> RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(userName, ct);
        var mine = customerId is null ? null : (await ReadSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.SubscriptionId == subscriptionId);
        if (customerId is null || mine is null)
            throw new MaxioGatewayException(HttpStatusCode.NotFound, "Subscription not found.");
        // The list row can lag; the subscription itself is the authority on state.
        return (customerId.Value, await ReadOwnedAsync(subscriptionId, ct) ?? mine);
    }

    private async Task<SubscriptionDto?> ReadOwnedAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await Call(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct), write: false);
        return Map(response.Subscription);
    }

    private static bool IsActiveOrTrialing(SubscriptionDto s) => s.State == SubscriptionState.Active.Value || s.State == SubscriptionState.Trialing.Value;

    private static bool IsHeldOn(SubscriptionDto s, string handle) =>
        s.PlanHandle == handle
        && s.State != SubscriptionState.Canceled.Value
        && s.State != SubscriptionState.Expired.Value
        && s.State != SubscriptionState.FailedToCreate.Value;

    private static SubscriptionDto? Map(Subscription? s)
    {
        if (s?.Id is null) return null;
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents;
        return new SubscriptionDto(
            s.Id.Value, s.Product?.Handle, s.Product?.Name, cents, cents / 100m,
            s.State?.Value, s.NextAssessmentAt, s.CanceledAt);
    }

    private static (string First, string Last) SplitName(string userName, string email)
    {
        var local = (email.Contains('@') ? email[..email.IndexOf('@')] : userName);
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : userName;
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Shopper";
        return (first, last);
    }

    private void Log(string correlationId, string op, int customerId, int subscriptionId, string? plan, string outcome)
        => _logger.LogInformation("Maxio {Op} correlation={Correlation} customer={Customer} subscription={Subscription} plan={Plan} outcome={Outcome}",
            op, correlationId, customerId, subscriptionId, plan, outcome);

    private static MaxioGatewayException Unreadable()
        => new(HttpStatusCode.BadGateway, "The billing provider returned a response that could not be processed.", outcomeUnknown: true);

    // ---------------------------------------------------------------- error boundary

    /// <summary>One ladder for every SDK call; the only place SDK exceptions are translated.</summary>
    private async Task<T> Call<T>(Func<Task<T>> call, bool write)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "Maxio response drift on {Call}", ex.Method);
            if (status is >= 200 and < 300 || status >= 500)
                throw new MaxioGatewayException(HttpStatusCode.BadGateway, "The billing provider returned a response that could not be processed.", write, ex);
            throw FromStatus(ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            throw FromStatus(ex.StatusCode, DetailOf(ex), ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new MaxioGatewayException(HttpStatusCode.GatewayTimeout, "The billing provider did not answer in time.", write, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new MaxioGatewayException(HttpStatusCode.BadGateway, "The billing provider is unreachable.", write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new MaxioGatewayException(HttpStatusCode.BadGateway, "The billing provider is unavailable.", false, ex);
        }
    }

    private MaxioGatewayException FromStatus(HttpStatusCode code, string? detail, Exception inner)
    {
        var n = (int)code;
        // Our credentials / our quota are not the caller's fault.
        if (n is 401 or 403)
        {
            _logger.LogError("Maxio refused our credentials ({Status})", n);
            return new(HttpStatusCode.BadGateway, "The billing provider is unavailable.", false, inner);
        }
        if (n == 429) return new(HttpStatusCode.ServiceUnavailable, "The billing provider is busy. Try again shortly.", false, inner);
        if (n is >= 400 and < 500)
        {
            _logger.LogWarning("Maxio refused the request with {Status}", n);
            return new(code, detail ?? $"The billing provider refused the request ({n}).", false, inner);
        }
        return new(HttpStatusCode.BadGateway, "The billing provider failed to process the request.", false, inner);
    }

    private static string? DetailOf(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var a): errors = a.Errors; break;
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var b): errors = b.Errors; break;
        }
        if (errors is not { Count: > 0 }) return null;
        var text = string.Join("; ", errors);
        return text.Length > 300 ? text[..300] : text;
    }
}
