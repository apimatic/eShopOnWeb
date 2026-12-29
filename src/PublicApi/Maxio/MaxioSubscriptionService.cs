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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record SubscribeResult(SubscriptionDto Subscription, bool Created);

/// <summary>
/// The one class that fronts the Maxio SDK. Every endpoint goes through <see cref="RunAsync{T}"/>, which holds the
/// call budget and converts every SDK failure into a <see cref="BillingException"/> with a caller-facing status.
/// </summary>
public class MaxioSubscriptionService
{
    // Every write passes this: the SDK never resends it. Reads keep the client's retries.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan VerifyBudget = TimeSpan.FromSeconds(15);

    // States in which a subscription no longer counts as held.
    private static readonly HashSet<string> EndOfLife = new(StringComparer.Ordinal)
        { "canceled", "expired", "failed_to_create", "trial_ended" };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _familyId;
    private readonly Turns _turns;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options, Turns turns,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _familyId = "handle:" + options.Value.ProductFamilyHandle!.Trim();
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public operations

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        RunAsync(ct, linkCaller: true, LoadPlansAsync);

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string user, CancellationToken ct) =>
        RunAsync<IReadOnlyList<SubscriptionDto>>(ct, linkCaller: true, async bt =>
        {
            var customer = await FindCustomerAsync(Reference(user), bt);
            if (customer?.Customer.Id is not int customerId) return Array.Empty<SubscriptionDto>();
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: bt);
            return subs.Where(s => s.Subscription?.Id != null).Select(s => ToDto(s.Subscription!)).ToList();
        });

    public Task<SubscribeResult> SubscribeAsync(string user, string? planHandle, CancellationToken ct) =>
        RunAsync(ct, linkCaller: false, async bt =>
        {
            var handle = await RequireOfferedPlanAsync(planHandle, bt);
            var reference = Reference(user);
            return await _turns.TakeAsync("user:" + reference, async () =>
            {
                var customerId = await EnsureCustomerAsync(reference, bt);

                // A live subscription of this customer to the same plan already exists: that is the answer.
                var existing = await FindLiveSubscriptionAsync(customerId, handle, bt);
                if (existing != null) return new SubscribeResult(ToDto(existing), false);

                var created = await SendAsync(
                    write: wt => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                // The catalog needs no card: invoice-style collection, no payment profile.
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                            }
                        }
                    }, SendOnce, wt),
                    result: r => r.Subscription,
                    verify: vt => FindLiveSubscriptionAsync(customerId, handle, vt),
                    repeatOnRefusal: true, bt);
                _logger.LogInformation("Maxio subscription {SubscriptionId} created for customer {CustomerId}, state {State}",
                    created.Id, customerId, created.State?.Value);
                return new SubscribeResult(ToDto(created), true);
            }, bt);
        });

    public Task<SubscriptionDto> SwitchAsync(string user, int subscriptionId, string? planHandle, CancellationToken ct) =>
        RunAsync(ct, linkCaller: false, async bt =>
        {
            var handle = await RequireOfferedPlanAsync(planHandle, bt);
            return await _turns.TakeAsync("sub:" + subscriptionId, async () =>
            {
                var current = await ReadOwnedAsync(user, subscriptionId, bt);
                if (IsLive(current) && string.Equals(current.Product?.Handle, handle, StringComparison.Ordinal))
                    return ToDto(current);   // already on that plan: the answer
                if (!IsLive(current))
                    throw new BillingException(409, "The subscription is not active and cannot be switched.");

                var moved = await SendAsync(
                    write: wt => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle }
                        }
                    }, SendOnce, wt),
                    result: r => r.Subscription,
                    verify: async vt =>
                    {
                        var s = (await _client.Subscriptions.ReadSubscription(
                            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: vt)).Subscription;
                        return s != null && IsLive(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal) ? s : null;
                    },
                    repeatOnRefusal: false, bt);
                _logger.LogInformation("Maxio subscription {SubscriptionId} switched to {Plan}", subscriptionId, handle);
                return ToDto(moved);
            }, bt);
        });

    public Task<SubscriptionDto> CancelAsync(string user, int subscriptionId, CancellationToken ct) =>
        RunAsync(ct, linkCaller: false, bt =>
            _turns.TakeAsync("sub:" + subscriptionId, async () =>
            {
                var current = await ReadOwnedAsync(user, subscriptionId, bt);
                if (IsCanceled(current)) return ToDto(current);   // already in that state: the answer

                var canceled = await SendAsync(
                    write: wt => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, wt),
                    result: r => r.Subscription,
                    verify: async vt =>
                    {
                        var s = (await _client.Subscriptions.ReadSubscription(
                            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: vt)).Subscription;
                        return s != null && IsCanceled(s) ? s : null;
                    },
                    repeatOnRefusal: false, bt);
                _logger.LogInformation("Maxio subscription {SubscriptionId} canceled", subscriptionId);
                return ToDto(canceled);
            }, bt));

    // ---------------------------------------------------------------- building blocks

    /// <summary>Holds the call budget. A read links the caller's abort token; a write runs on the budget alone.</summary>
    private async Task<T> RunAsync<T>(CancellationToken caller, bool linkCaller, Func<CancellationToken, Task<T>> work)
    {
        using var cts = linkCaller ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && caller.IsCancellationRequested))
        {
            throw Translate(ex);
        }
    }

    private async Task<PlanList> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = _familyId, Page = page, PerPage = PlanPageSize },
                cancellationToken: ct);
            foreach (var p in products.Select(x => x.Product).Where(p => p?.Handle != null && p.ArchivedAt == null))
            {
                plans.Add(new PlanDto
                {
                    Handle = p.Handle, Name = p.Name, Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0, Interval = p.Interval, IntervalUnit = p.IntervalUnit?.Value
                });
            }
            if (products.Count < PlanPageSize) return new PlanList(plans, false);
        }
        return new PlanList(plans, true);   // the cap was reached: the list may be incomplete
    }

    /// <summary>Cross-operation invariant: a plan handle must be one the plan list returns.</summary>
    private async Task<string> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var list = await LoadPlansAsync(ct);
        var match = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (match != null) return match.Handle!;
        if (list.IsTruncated) throw new BillingException(503, "The plan catalog could not be read completely; try again later.");
        throw new BillingException(400, $"'{handle}' is not an available plan.");
    }

    private async Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            if (!string.Equals(found.Customer.Reference, reference, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(502, "Billing returned an unexpected customer.");
            return found;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string reference, CancellationToken bt)
    {
        var customer = await FindCustomerAsync(reference, bt)
            ?? await SendAsync(
                write: wt => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest { Customer = NewCustomer(reference) }
                }, SendOnce, wt),
                result: r => r,
                verify: vt => FindCustomerAsync(reference, vt),
                repeatOnRefusal: true, bt);
        return customer.Customer.Id ?? throw new BillingException(502, "Billing returned a customer without an id.");
    }

    private static CreateCustomer NewCustomer(string reference)
    {
        var at = reference.IndexOf('@');
        var local = at > 0 ? reference[..at] : reference;
        return new CreateCustomer
        {
            Reference = reference,
            Email = at > 0 ? reference : reference + "@users.invalid",
            FirstName = local.Length > 0 ? local : "Shopper",
            LastName = "Shopper"   // the identity record holds no name parts
        };
    }

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, string handle, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return subs.Select(s => s.Subscription).FirstOrDefault(s =>
            s != null && IsLive(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal));
    }

    /// <summary>Reads the subscription and refuses (404) unless it belongs to the caller's customer.</summary>
    private async Task<Subscription> ReadOwnedAsync(string user, int subscriptionId, CancellationToken ct)
    {
        var notFound = new BillingException(404, "Subscription not found.");
        var customer = await FindCustomerAsync(Reference(user), ct);
        if (customer?.Customer.Id is not int customerId) throw notFound;
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw notFound;
        }
        if (sub?.Customer?.Id != customerId)
        {
            _logger.LogWarning("Subscription {SubscriptionId} requested by a user who does not own it", subscriptionId);
            throw notFound;
        }
        return sub;
    }

    /// <summary>
    /// Sends a write once. After a dropped connection, a timeout, an unreadable 2xx (and, on a repeat write, a refusal
    /// saying it exists) the read runs once: a match is the success; no match keeps the error, or says the outcome is unknown.
    /// </summary>
    private async Task<TOut> SendAsync<TResp, TOut>(Func<CancellationToken, Task<TResp>> write, Func<TResp, TOut?> result,
        Func<CancellationToken, Task<TOut?>> verify, bool repeatOnRefusal, CancellationToken bt) where TOut : class
    {
        try
        {
            var response = await write(bt);
            var value = result(response);
            if (value != null) return value;
            // a 2xx with no subscription in it: unknown outcome
            return await VerifyOrUnknownAsync(verify, new BillingException(502, "empty response"), unknown: true);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            return await VerifyOrUnknownAsync(verify, ex, unknown: true);
        }
        catch (ApiException ex) when (repeatOnRefusal && ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity
                                      && ex is not ResponseDeserializationException)
        {
            return await VerifyOrUnknownAsync(verify, ex, unknown: false);
        }
    }

    private async Task<TOut> VerifyOrUnknownAsync<TOut>(Func<CancellationToken, Task<TOut?>> verify, Exception cause, bool unknown)
        where TOut : class
    {
        _logger.LogWarning(cause, "Write ended without a usable answer; reading back to settle it");
        using var cts = new CancellationTokenSource(VerifyBudget);
        var found = await verify(cts.Token);
        if (found != null) return found;
        if (unknown)
            throw new BillingException(504, "The outcome of the request is unknown; check your subscriptions before retrying.", cause);
        ExceptionDispatchInfoThrow(cause);
        return null!;
    }

    private static void ExceptionDispatchInfoThrow(Exception ex) =>
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();

    private static bool IsUnknownOutcome(Exception ex) => ex is SdkConnectionException // includes SdkTimeoutException
        or OperationCanceledException
        or ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices };

    /// <summary>One mapping from SDK failure kind to the status our caller sees, used by every endpoint.</summary>
    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case BillingException b:
                return b;
            case SdkTimeoutException or OperationCanceledException:
                _logger.LogWarning(ex, "Maxio call timed out");
                return new BillingException(504, "Billing did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Maxio unreachable");
                return new BillingException(502, "Billing is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new BillingException(502, "Billing is unavailable.", ex);
            case ApiException api:
                _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", (int)api.StatusCode, api.Method,
                    api.RequestUri, Detail(api));
                var status = (int)api.StatusCode;
                return status switch
                {
                    401 or 403 => new BillingException(502, "Billing is unavailable.", ex),
                    429 => new BillingException(503, "Billing is busy; try again shortly.", ex),
                    404 => new BillingException(404, "Not found.", ex),
                    409 or 422 => new BillingException(status, Detail(api), ex),
                    >= 400 and < 500 => new BillingException(400, Detail(api), ex),
                    _ => new BillingException(502, "Billing returned an unexpected answer.", ex),
                };
            default:
                _logger.LogError(ex, "Unexpected error in billing");
                return new BillingException(500, "Unexpected error.", ex);
        }
    }

    private static string Detail(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            default:
                return $"Billing rejected the request (HTTP {(int)ex.StatusCode}).";
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The Maxio customer reference: the token's user name, normalised (identity user names are case-insensitive).</summary>
    public static string Reference(string user) => user.Trim().ToLowerInvariant();

    private static bool IsLive(Subscription s) => s.State != null && !EndOfLife.Contains(s.State.Value);
    private static bool IsCanceled(Subscription s) => s.State?.Value == "canceled";

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        IsActive = IsLive(s),
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.Product?.PriceInCents ?? 0,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt
    };
}
