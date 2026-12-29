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
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscription use cases on top of Maxio (system of record). Every failure leaves as a <see cref="BillingException"/>
/// carrying a caller-safe status and message.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;

    // Every write is sent exactly once: the SDK would otherwise resend a DELETE on a 5xx / dropped connection and any verb on a 503.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(30) };

    // States that still count as "the shopper holds this subscription".
    private static readonly HashSet<string> LiveStates = new()
    {
        SubscriptionState.Active.Value, SubscriptionState.Trialing.Value, SubscriptionState.PastDue.Value,
        SubscriptionState.SoftFailure.Value, SubscriptionState.Unpaid.Value,
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly SubscriptionLocks _locks;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly TimeSpan _budget;
    private readonly CollectionMethod? _collectionMethod;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, SubscriptionLocks locks, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _locks = locks;
        _logger = logger;
        _budget = TimeSpan.FromSeconds(settings.CallBudgetSeconds);
        CollectionMethod.TryGetKnownValue(settings.PaymentCollectionMethod.Trim().ToLowerInvariant(), out _collectionMethod);
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) =>
        Read("list-plans", async token =>
        {
            var result = new PlanListResult();
            var familyId = "handle:" + _settings.ProductFamilyHandle;
            for (var page = 1; ; page++)
            {
                IReadOnlyList<ProductResponse> items;
                try
                {
                    items = await _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest { ProductFamilyId = familyId, Page = page, PerPage = PlanPageSize },
                        cancellationToken: token);
                }
                catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    // Unknown family = our configuration is wrong, not an empty catalog.
                    throw new BillingException(502, "The configured product family was not found.", ex);
                }

                foreach (var p in items.Select(i => i.Product))
                {
                    if (p?.Handle is null || p.ArchivedAt is not null) continue;
                    result.Plans.Add(new PlanDto
                    {
                        Handle = p.Handle,
                        Name = p.Name ?? p.Handle,
                        PriceInCents = p.PriceInCents ?? 0,
                        Interval = p.Interval,
                        IntervalUnit = p.IntervalUnit?.Value,
                    });
                }

                if (items.Count < PlanPageSize) break;
                if (page >= MaxPlanPages) { result.IsComplete = false; break; }
            }
            result.Plans = result.Plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
            return result;
        }, ct);

    private async Task EnsureOffered(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(422, "A plan handle is required.");
        var plans = await ListPlansAsync(ct);
        if (plans.Plans.Any(p => p.Handle == planHandle)) return;
        // Not found in a truncated list proves nothing: fail closed instead of claiming the plan is unknown.
        if (!plans.IsComplete) throw new BillingException(502, "The plan catalog could not be fully read.");
        throw new BillingException(422, $"'{planHandle}' is not an available plan.");
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(Caller caller, string planHandle, CancellationToken ct)
    {
        await EnsureOffered(planHandle, ct);

        return await _locks.TakeTurn("cust:" + caller.Reference, async () =>
        {
            var customerId = await EnsureCustomer(caller, ct);

            var existing = await FindLive(customerId, planHandle, ct);
            if (existing is not null)
            {
                _logger.LogInformation("subscribe: repeat answered by read, customer {Ref} plan {Plan} subscription {Id}", caller.Reference, planHandle, existing.Id);
                return Map(existing);
            }

            var sub = await Write("create-subscription", async token =>
                    (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription { ProductHandle = planHandle, CustomerId = customerId, PaymentCollectionMethod = _collectionMethod },
                        },
                    }, requestOptions: SendOnce, cancellationToken: token)).Subscription,
                token => FindLive(customerId, planHandle, token));
            _logger.LogInformation("subscribe: created subscription {Id} plan {Plan} customer {Ref}", sub.Id, planHandle, caller.Reference);
            return Map(sub);
        }, ct);
    }

    private async Task<int> EnsureCustomer(Caller caller, CancellationToken ct)
    {
        var existing = await FindCustomer(caller.Reference, ct);
        if (existing?.Id is int id) return id;

        if (string.IsNullOrWhiteSpace(caller.Email))
            throw new BillingException(422, "Your account has no email address, which billing requires.");

        var localPart = caller.Email!.Split('@')[0];
        var created = await Write("create-customer", async token =>
                (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(localPart) ? caller.UserName : localPart,
                            LastName = "eShopOnWeb",
                            Email = caller.Email,
                            Reference = caller.Reference,
                        },
                    },
                }, requestOptions: SendOnce, cancellationToken: token)).Customer,
            async token => await FindCustomer(caller.Reference, token),
            reconcileOnRefusal: true);
        return created.Id ?? throw new BillingException(502, "Billing returned a customer without an id.");
    }

    private Task<Customer?> FindCustomer(string reference, CancellationToken ct) =>
        Read("read-customer", async token =>
        {
            try
            {
                var c = (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: token)).Customer;
                // A lookup answer must be this caller's own customer.
                return c.Reference == reference ? c : null;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, ct);

    private async Task<Subscription?> FindLive(int customerId, string planHandle, CancellationToken ct) =>
        (await ListSubs(customerId, ct)).FirstOrDefault(s => s.Product?.Handle == planHandle && IsLive(s));

    private Task<List<Subscription>> ListSubs(int customerId, CancellationToken ct) =>
        Read("list-customer-subscriptions", async token =>
            (await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token))
            .Select(r => r.Subscription).OfType<Subscription>().ToList(), ct);

    // ------------------------------------------------------ my-subscriptions

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(Caller caller, CancellationToken ct)
    {
        var customer = await FindCustomer(caller.Reference, ct);
        if (customer?.Id is not int id) return Array.Empty<SubscriptionDto>();
        return (await ListSubs(id, ct)).Select(Map).ToList();
    }

    // --------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchPlanAsync(Caller caller, int subscriptionId, string planHandle, CancellationToken ct)
    {
        await EnsureOffered(planHandle, ct);

        return await _locks.TakeTurn("sub:" + subscriptionId, async () =>
        {
            var current = await ReadOwned(caller, subscriptionId, ct);
            if (current.Product?.Handle == planHandle && IsLive(current))
            {
                _logger.LogInformation("switch: repeat answered by read, subscription {Id} plan {Plan}", subscriptionId, planHandle);
                return Map(current);
            }
            if (!IsMigratable(current))
                throw new BillingException(409, "This subscription cannot change plan in its current state.");

            var sub = await Write("migrate-subscription", async token =>
                    (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, requestOptions: SendOnce, cancellationToken: token)).Subscription,
                async token =>
                {
                    var s = await ReadOwned(caller, subscriptionId, token);
                    return s.Product?.Handle == planHandle && IsLive(s) ? s : null;
                });
            _logger.LogInformation("switch: subscription {Id} now on {Plan}", subscriptionId, planHandle);
            return Map(sub);
        }, ct);
    }

    // --------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(Caller caller, int subscriptionId, CancellationToken ct) =>
        _locks.TakeTurn("sub:" + subscriptionId, async () =>
        {
            var current = await ReadOwned(caller, subscriptionId, ct);
            if (current.State == SubscriptionState.Canceled)
            {
                _logger.LogInformation("cancel: repeat answered by read, subscription {Id}", subscriptionId);
                return Map(current);
            }

            var sub = await Write("cancel-subscription", async token =>
                    (await _client.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                    }, requestOptions: SendOnce, cancellationToken: token)).Subscription,
                async token =>
                {
                    var s = await ReadOwned(caller, subscriptionId, token);
                    return s.State == SubscriptionState.Canceled ? s : null;
                });
            _logger.LogInformation("cancel: subscription {Id} canceled", subscriptionId);
            return Map(sub);
        }, ct);

    /// <summary>Reads a subscription and proves it belongs to the caller; anything else is a 404 (existence is not revealed).</summary>
    private async Task<Subscription> ReadOwned(Caller caller, int subscriptionId, CancellationToken ct)
    {
        var sub = await Read("read-subscription", async token =>
        {
            try
            {
                return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: token)).Subscription;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, ct);
        if (sub is null || sub.Customer?.Reference != caller.Reference)
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    // -------------------------------------------------------------- helpers

    private static bool IsLive(Subscription s) => s.State is not null && LiveStates.Contains(s.State.Value);

    private static bool IsMigratable(Subscription s) =>
        s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static SubscriptionDto Map(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>Runs a read under the call budget linked to the caller's abort token; failures become BillingExceptions.</summary>
    private async Task<T> Read<T>(string op, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_budget);
        try
        {
            return await call(cts.Token);
        }
        catch (Exception ex) when (ex is not BillingException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            throw Translate(op, ex);
        }
    }

    /// <summary>
    /// Runs a write once on the call budget alone (a client hang-up never cuts it after Maxio may have acted).
    /// After a dropped connection/timeout/unreadable 2xx — or, when asked, a 4xx refusal — the read-back runs once:
    /// a match is the success; no match is an "outcome unknown" 5xx. Any other error stands; the write is never resent.
    /// </summary>
    private async Task<TResult> Write<TResult>(string op, Func<CancellationToken, Task<TResult?>> write,
        Func<CancellationToken, Task<TResult?>> readBack, bool reconcileOnRefusal = false) where TResult : class
    {
        using var cts = new CancellationTokenSource(_budget);
        try
        {
            var result = await write(cts.Token);
            return result ?? throw new BillingException(502, "Billing returned an unreadable result; the outcome is unknown.");
        }
        catch (Exception ex) when (ex is not BillingException && (IsAmbiguous(ex) || (reconcileOnRefusal && ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity })))
        {
            _logger.LogWarning(ex, "{Op}: ambiguous outcome, reconciling by read", op);
            TResult? found;
            try
            {
                using var rcts = new CancellationTokenSource(_budget);
                found = await readBack(rcts.Token);
            }
            catch (Exception) when (IsAmbiguous(ex)) { throw Unknown(op, ex); }
            if (found is not null) return found;
            throw IsAmbiguous(ex) ? Unknown(op, ex) : Translate(op, ex);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(op, ex);
        }
    }

    private static bool IsAmbiguous(Exception ex) =>
        ex is SdkConnectionException ||                                                         // includes SdkTimeoutException
        ex is OperationCanceledException ||                                                     // our own budget elapsed
        (ex is ResponseDeserializationException r && (int)r.StatusCode is >= 200 and < 300);

    private BillingException Unknown(string op, Exception ex)
    {
        _logger.LogError(ex, "{Op}: outcome unknown", op);
        return new BillingException(504, "The billing system did not confirm the change; its outcome is unknown. Check your subscriptions before retrying.", ex);
    }

    private BillingException Translate(string op, Exception ex)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = ProviderDetail(api);
                if (status is 401 or 403)
                {
                    _logger.LogError(ex, "{Op}: Maxio rejected our credentials ({Status})", op, status);
                    return new BillingException(502, "Billing is unavailable.", ex);
                }
                if (status == 429)
                {
                    _logger.LogWarning("{Op}: Maxio rate limit (429)", op);
                    return new BillingException(503, "Billing is temporarily busy; try again shortly.", ex);
                }
                if (status is 404 or 409 or 422)
                {
                    _logger.LogWarning("{Op}: Maxio refused with {Status}: {Detail}", op, status, detail);
                    return new BillingException(status, string.IsNullOrEmpty(detail) ? "The billing system refused the request." : detail, ex);
                }
                _logger.LogError(ex, "{Op}: Maxio answered {Status}", op, status);
                return new BillingException(502, "Billing returned an unexpected response.", ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "{Op}: timed out", op);
                return new BillingException(504, "Billing did not answer in time.", ex);
            case OperationCanceledException:
                _logger.LogError(ex, "{Op}: call budget elapsed", op);
                return new BillingException(504, "Billing did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "{Op}: connection failure", op);
                return new BillingException(503, "Billing is unreachable.", ex);
            default:
                _logger.LogError(ex, "{Op}: unexpected failure", op);
                return new BillingException(502, "Billing failed unexpectedly.", ex);
        }
    }

    /// <summary>Provider-written validation messages (safe to show) for the typed 4xx bodies we know.</summary>
    private static string ProviderDetail(ApiException api)
    {
        switch (api)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l):
                return string.Join(" ", l.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l):
                return string.Join(" ", l.Errors);
            case ApiException<CreateCustomerError>:
                return "The billing system rejected the customer details.";
            default:
                return api.StatusCode == HttpStatusCode.NotFound ? "Not found." : "";
        }
    }
}
