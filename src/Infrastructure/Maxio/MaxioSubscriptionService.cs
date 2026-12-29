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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing adapter. Every write is sent exactly once (retries off); a write whose outcome is
/// unknown (dropped connection / timeout / unreadable 2xx) is settled by a read that proves it took effect.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int PlanMaxPages = 5;

    /// <summary>Shared retries-off options passed to every write.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly StripedLocks _locks;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioOptions> options,
        StripedLocks locks,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _locks = locks;
        _logger = logger;
    }

    private TimeSpan Budget => TimeSpan.FromSeconds(_options.RequestBudgetSeconds);

    // ---------------------------------------------------------------- plans

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken)
    {
        // A read: also stops when the caller goes away.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(Budget);
        return await GuardRead(() => ReadPlansAsync(cts.Token));
    }

    private async Task<SubscriptionPlanList> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var complete = true;
        for (var page = 1; ; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                },
                cancellationToken: ct);

            foreach (var item in products)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p?.Handle) || p.ArchivedAt is not null) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new SubscriptionPlan(p.Handle, p.Name ?? p.Handle, cents, cents / 100m, p.Interval, p.IntervalUnit?.Value));
            }

            if (products.Count < PlanPageSize) break;
            if (page >= PlanMaxPages) { complete = false; break; }
        }
        return new SubscriptionPlanList(plans, complete);
    }

    /// <summary>Invariant: a handle must be one the application offers. An unreadable/cut-short list is never "not offered".</summary>
    private async Task EnsurePlanOffered(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.PlanNotOffered, "A plan handle is required.");
        var list = await GuardRead(() => ReadPlansAsync(ct));
        if (list.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (!list.Complete)
            throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "The plan list could not be read completely.");
        throw new SubscriptionException(SubscriptionFailure.PlanNotOffered, $"Plan '{planHandle}' is not offered.");
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionSummary> SubscribeAsync(SubscriberIdentity subscriber, string planHandle, CancellationToken cancellationToken)
        => _locks.RunAsync("u:" + subscriber.Reference, async () =>
        {
            // Writes run on the budget alone: a hang-up never cuts a write after the provider may have acted.
            using var cts = new CancellationTokenSource(Budget);
            var ct = cts.Token;

            await EnsurePlanOffered(planHandle, ct);
            var customerId = await EnsureCustomer(subscriber, ct);

            var existing = await FindLiveOnPlan(customerId, planHandle, ct);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe repeat matched: customer {CustomerId} subscription {SubscriptionId} plan {Plan}", customerId, existing.SubscriptionId, planHandle);
                return existing;
            }

            var created = await SendWrite(
                async () =>
                {
                    var r = await _client.Subscriptions.CreateSubscription(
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
                        cancellationToken: ct);
                    return Map(r.Subscription)?.Summary ?? throw new SubscriptionException(SubscriptionFailure.UnknownOutcome, "Subscription response was empty.");
                },
                () => FindLiveOnPlan(customerId, planHandle, ct),
                "create subscription");
            _logger.LogInformation("Subscription {SubscriptionId} created for customer {CustomerId} on plan {Plan}", created.SubscriptionId, customerId, planHandle);
            return created;
        }, cancellationToken);

    private async Task<int> EnsureCustomer(SubscriberIdentity subscriber, CancellationToken ct)
    {
        var id = await FindCustomerId(subscriber.Reference, ct);
        if (id is not null) return id.Value;

        var email = subscriber.Email;
        var first = email.Contains('@') ? email[..email.IndexOf('@')] : subscriber.UserName;
        if (string.IsNullOrWhiteSpace(first)) first = "Shopper";

        var created = await SendWriteValue(
            async () =>
            {
                var r = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = "Shopper",
                                Email = email,
                                Reference = subscriber.Reference,
                            },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: ct);
                return r.Customer?.Id ?? throw new SubscriptionException(SubscriptionFailure.UnknownOutcome, "Customer response was empty.");
            },
            async () => await FindCustomerId(subscriber.Reference, ct),
            "create customer",
            settleOnRejection: true);
        _logger.LogInformation("Maxio customer {CustomerId} ensured", created);
        return created;
    }

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            throw Translate(ex, "read customer");
        }
    }

    private async Task<SubscriptionSummary?> FindLiveOnPlan(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await ListForCustomer(customerId, ct);
        return subs.FirstOrDefault(s => IsLive(s.State) && s.PlanHandle == planHandle);
    }

    // ---------------------------------------------------------------- read

    public async Task<IReadOnlyList<SubscriptionSummary>> ListSubscriptionsAsync(SubscriberIdentity subscriber, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(Budget);
        var customerId = await FindCustomerId(subscriber.Reference, cts.Token);
        if (customerId is null) return Array.Empty<SubscriptionSummary>();
        return await ListForCustomer(customerId.Value, cts.Token);
    }

    private async Task<IReadOnlyList<SubscriptionSummary>> ListForCustomer(int customerId, CancellationToken ct)
    {
        return await GuardRead(async () =>
        {
            var r = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
            return (IReadOnlyList<SubscriptionSummary>)r
                .Select(x => Map(x.Subscription))
                .Where(s => s is not null
                    && string.Equals(s.FamilyHandle, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
                .Select(s => s!.Summary)
                .ToList();
        });
    }

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionSummary> SwitchPlanAsync(SubscriberIdentity subscriber, int subscriptionId, string planHandle, CancellationToken cancellationToken)
        => _locks.RunAsync("s:" + subscriptionId, async () =>
        {
            using var cts = new CancellationTokenSource(Budget);
            var ct = cts.Token;

            var current = await ReadOwned(subscriber, subscriptionId, ct);
            await EnsurePlanOffered(planHandle, ct);

            if (current.PlanHandle == planHandle && IsLive(current.State))
                return current; // repeat: already on the requested plan
            if (!(current.State == SubscriptionState.Active.Value || current.State == SubscriptionState.Trialing.Value))
                throw new SubscriptionException(SubscriptionFailure.InvalidState, $"A subscription in state '{current.State}' cannot change plan.");

            var result = await SendWrite(
                async () =>
                {
                    var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                            },
                        },
                        requestOptions: SendOnce,
                        cancellationToken: ct);
                    return Map(r.Subscription)?.Summary ?? throw new SubscriptionException(SubscriptionFailure.UnknownOutcome, "Migration response was empty.");
                },
                async () =>
                {
                    var s = await ReadSubscription(subscriptionId, ct);
                    return s is not null && s.PlanHandle == planHandle && IsLive(s.State) ? s : null;
                },
                "switch plan");
            _logger.LogInformation("Subscription {SubscriptionId} switched to plan {Plan}", subscriptionId, planHandle);
            return result;
        }, cancellationToken);

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionSummary> CancelAsync(SubscriberIdentity subscriber, int subscriptionId, CancellationToken cancellationToken)
        => _locks.RunAsync("s:" + subscriptionId, async () =>
        {
            using var cts = new CancellationTokenSource(Budget);
            var ct = cts.Token;

            var current = await ReadOwned(subscriber, subscriptionId, ct);
            if (!IsLive(current.State))
                return current; // repeat: already not active

            var result = await SendWrite(
                async () =>
                {
                    var r = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        requestOptions: SendOnce,
                        cancellationToken: ct);
                    return Map(r.Subscription)?.Summary ?? throw new SubscriptionException(SubscriptionFailure.UnknownOutcome, "Cancel response was empty.");
                },
                async () =>
                {
                    var s = await ReadSubscription(subscriptionId, ct);
                    return s is not null && !IsLive(s.State) ? s : null;
                },
                "cancel subscription");
            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            return result;
        }, cancellationToken);

    // ---------------------------------------------------------------- shared

    /// <summary>Reads a subscription and requires it to belong to the caller; otherwise NotFound (ids are not probeable).</summary>
    private async Task<SubscriptionSummary> ReadOwned(SubscriberIdentity subscriber, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerId(subscriber.Reference, ct);
        var raw = await ReadRaw(subscriptionId, ct);
        if (customerId is null || raw is null || raw.Customer?.Id != customerId)
        {
            _logger.LogWarning("Subscription {SubscriptionId} not found for caller (ownership check)", subscriptionId);
            throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
        }
        return Map(raw)!.Summary;
    }

    private async Task<SubscriptionSummary?> ReadSubscription(int subscriptionId, CancellationToken ct)
        => Map(await ReadRaw(subscriptionId, ct))?.Summary;

    private async Task<Subscription?> ReadRaw(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            throw Translate(ex, "read subscription");
        }
    }

    private sealed record Mapped(SubscriptionSummary Summary, string? FamilyHandle)
    {
        public int SubscriptionId => Summary.SubscriptionId;
        public string State => Summary.State;
        public string? PlanHandle => Summary.PlanHandle;
    }

    private static Mapped? Map(Subscription? s)
    {
        if (s?.Id is null) return null;
        var p = s.Product;
        var cents = s.ProductPriceInCents ?? p?.PriceInCents;
        var summary = new SubscriptionSummary(
            s.Id.Value,
            p?.Handle,
            p?.Name,
            cents,
            cents / 100m,
            p?.Interval,
            p?.IntervalUnit?.Value,
            s.State?.Value ?? "unknown",
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            s.CanceledAt);
        return new Mapped(summary, p?.ProductFamily?.Handle);
    }

    private static bool IsLive(string state) => state switch
    {
        "canceled" or "expired" or "failed_to_create" or "trial_ended" or "unpaid" => false,
        _ => true,
    };

    private async Task<T> GuardRead<T>(Func<Task<T>> read)
    {
        try { return await read(); }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            throw Translate(ex, "read");
        }
    }

    /// <summary>
    /// Sends a write once. On a dropped connection, timeout or unreadable 2xx the proof read runs once: a match is
    /// the success, otherwise the outcome is unknown. With <paramref name="settleOnRejection"/> a 4xx refusal also runs
    /// the proof read (the thing may already exist). Any other error answer stands.
    /// </summary>
    private async Task<T> SendWriteValue<T>(Func<Task<T>> write, Func<Task<T?>> proof, string what, bool settleOnRejection = false)
        where T : struct
    {
        try { return await write(); }
        catch (Exception ex) when (IsUnknownOutcome(ex) || (settleOnRejection && ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity }))
        {
            _logger.LogWarning(ex, "Outcome of '{Write}' unclear; confirming with a read", what);
            T? found;
            try { found = await proof(); }
            catch (SubscriptionException) when (!settleOnRejection || IsUnknownOutcome(ex)) { throw new SubscriptionException(SubscriptionFailure.UnknownOutcome, $"The outcome of '{what}' is unknown.", ex); }
            if (found is not null) return found.Value;
            if (IsUnknownOutcome(ex))
                throw new SubscriptionException(SubscriptionFailure.UnknownOutcome, $"The outcome of '{what}' is unknown.", ex);
            throw Translate(ex, what);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            throw Translate(ex, what);
        }
    }

    private async Task<T> SendWrite<T>(Func<Task<T>> write, Func<Task<T?>> proof, string what)
        where T : class
    {
        try { return await write(); }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            _logger.LogWarning(ex, "Outcome of '{Write}' unclear; confirming with a read", what);
            T? found;
            try { found = await proof(); }
            catch (SubscriptionException) { throw new SubscriptionException(SubscriptionFailure.UnknownOutcome, $"The outcome of '{what}' is unknown.", ex); }
            return found ?? throw new SubscriptionException(SubscriptionFailure.UnknownOutcome, $"The outcome of '{what}' is unknown.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            throw Translate(ex, what);
        }
    }

    private static bool IsUnknownOutcome(Exception ex) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ResponseDeserializationException r => (int)r.StatusCode is >= 200 and < 300,
        _ => false,
    };

    private SubscriptionException Translate(Exception ex, string what)
    {
        switch (ex)
        {
            case ApiException api:
                var detail = api switch
                {
                    ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
                    ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
                    _ => null,
                };
                _logger.LogWarning("Maxio '{What}' answered HTTP {Status}: {Detail}", what, (int)api.StatusCode, detail ?? "(no detail)");
                var status = (int)api.StatusCode;
                if (status is 401 or 403)
                    return new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Billing provider unavailable.", ex);
                if (status == 429 || status >= 500)
                    return new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Billing provider temporarily unavailable.", ex);
                if (status == 404)
                    return new SubscriptionException(SubscriptionFailure.NotFound, "Not found.", ex);
                if (api is ResponseDeserializationException)
                    return new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Billing provider returned an unreadable response.", ex);
                return new SubscriptionException(SubscriptionFailure.Rejected, detail ?? $"The billing provider rejected the request ({what}).", ex);
            case SdkException:
                _logger.LogError(ex, "Maxio '{What}' failed without a usable answer", what);
                return new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Billing provider unreachable.", ex);
            default:
                throw ex is SubscriptionException se ? se : new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Billing failure.", ex);
        }
    }
}
