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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(SubscriptionCaller caller, string planHandle, CancellationToken ct);
    Task<SubscriptionList> ListMySubscriptionsAsync(SubscriptionCaller caller, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(SubscriptionCaller caller, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(SubscriptionCaller caller, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// The one class that talks to Maxio Advanced Billing. Maxio is the system of record: nothing is stored
/// locally, and every repeat is settled against Maxio's own record (see <see cref="Converge"/>).
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 5;

    /// <summary>One deadline per inbound request, shared by every SDK call the request makes.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(50);

    /// <summary>The SDK never resends a write; <see cref="Converge"/> owns the re-find. Maxio product migrations can be slow, hence the longer per-attempt window.</summary>
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(25) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly string _family;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _family = settings.Value.ProductFamilyHandle!.Trim();
        _logger = logger;
    }

    // ---------------------------------------------------------------- public operations

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Read(ct, async t =>
        {
            var (plans, truncated) = await FetchPlans(t);
            return new PlanList(plans.Select(ToPlan).ToList(), truncated);
        });

    public Task<SubscriptionDto> SubscribeAsync(SubscriptionCaller caller, string planHandle, CancellationToken ct) =>
        Write(async t =>
        {
            await RequirePlan(planHandle, t);
            var customerId = await EnsureCustomer(caller, t);

            var sub = await _converge.Once<Subscription>($"sub:{caller.UserKey}:{planHandle.ToLowerInvariant()}",
                async c =>
                {
                    var (subs, truncated) = await ListCustomerSubscriptions(customerId, c);
                    var match = subs.FirstOrDefault(s => IsLive(s) && SameHandle(s.Product?.Handle, planHandle));
                    if (match is null && truncated)
                        throw new SubscriptionException(SubscriptionFailure.Unavailable,
                            "Your subscriptions could not be fully read right now; please try again.");
                    return match;
                },
                async c =>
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
                                    // No subscription Reference: Maxio keeps it unique forever, which would block a re-subscribe
                                    // after a cancel. The find is by customer + plan + live state instead.
                                    // No card is captured by this API, so Maxio must not try to charge one.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                }
                            }
                        }, NoRetry, c);
                    return created.Subscription ?? throw Unreadable("subscribe");
                }, t);

            return ToDto(sub);
        });

    public Task<SubscriptionList> ListMySubscriptionsAsync(SubscriptionCaller caller, CancellationToken ct) =>
        Read(ct, async t =>
        {
            var customer = await FindCustomer(caller.UserKey, t);
            if (customer?.Id is not int customerId) return new SubscriptionList(new(), false);
            var (subs, truncated) = await ListCustomerSubscriptions(customerId, t);
            return new SubscriptionList(subs.Select(ToDto).ToList(), truncated);
        });

    public Task<SubscriptionDto> SwitchAsync(SubscriptionCaller caller, int subscriptionId, string planHandle, CancellationToken ct) =>
        Write(async t =>
        {
            var owned = await RequireOwned(caller, subscriptionId, t);
            await RequirePlan(planHandle, t);

            if (SameHandle(owned.Product?.Handle, planHandle)) return ToDto(owned);
            if (!IsLive(owned))
                throw new SubscriptionException(SubscriptionFailure.Conflict,
                    "Only an active subscription can be moved to another plan.");

            var moved = await _converge.Once<Subscription>($"switch:{subscriptionId}",
                async c =>
                {
                    var current = await ReadSubscription(subscriptionId, c);
                    return SameHandle(current.Product?.Handle, planHandle) ? current : null;
                },
                async c =>
                {
                    var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                            }
                        }, NoRetry, c);
                    return r.Subscription ?? throw Unreadable("switch");
                }, t);

            return ToDto(moved);
        });

    public Task<SubscriptionDto> CancelAsync(SubscriptionCaller caller, int subscriptionId, CancellationToken ct) =>
        Write(async t =>
        {
            var owned = await RequireOwned(caller, subscriptionId, t);
            if (IsCanceled(owned)) return ToDto(owned);

            var canceled = await _converge.Once<Subscription>($"cancel:{subscriptionId}",
                async c =>
                {
                    var current = await ReadSubscription(subscriptionId, c);
                    return IsCanceled(current) ? current : null;
                },
                async c =>
                {
                    var r = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, c);
                    return r.Subscription ?? throw Unreadable("cancel");
                }, t);

            return ToDto(canceled);
        });

    // ---------------------------------------------------------------- building blocks

    private async Task<(List<Product> Plans, bool Truncated)> FetchPlans(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> batch;
            try
            {
                batch = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_family}",
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new SubscriptionException(SubscriptionFailure.Upstream,
                    "The subscription catalog is not available.", ex);
            }

            plans.AddRange(batch.Select(b => b.Product).Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null));
            if (batch.Count < PageSize) return (plans, false);
        }

        return (plans, true);
    }

    /// <summary>Invariant: only a plan the configured family offers may be subscribed or switched to.</summary>
    private async Task RequirePlan(string planHandle, CancellationToken ct)
    {
        var (plans, truncated) = await FetchPlans(ct);
        if (plans.Any(p => SameHandle(p.Handle, planHandle))) return;
        if (truncated)
            throw new SubscriptionException(SubscriptionFailure.Unavailable,
                "The plan catalog could not be fully read right now; please try again.");
        throw new SubscriptionException(SubscriptionFailure.NotFound, $"Unknown plan '{planHandle}'.");
    }

    private async Task<Customer?> FindCustomer(string userKey, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userKey }, cancellationToken: ct);
            var c = r.Customer;
            return c.Id is not null && string.Equals(c.Reference, userKey, StringComparison.OrdinalIgnoreCase) ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(SubscriptionCaller caller, CancellationToken ct)
    {
        var customer = await _converge.Once<Customer>($"cust:{caller.UserKey}",
            c => FindCustomer(caller.UserKey, c),
            async c =>
            {
                var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = caller.FirstName,
                            LastName = caller.LastName,
                            Email = caller.Email,
                            Reference = caller.UserKey,
                        }
                    }
                }, NoRetry, c);
                return r.Customer;
            }, ct);
        return customer.Id ?? throw Unreadable("customer");
    }

    private async Task<(List<Subscription> Subs, bool Truncated)> ListCustomerSubscriptions(int customerId, CancellationToken ct)
    {
        var subs = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PageSize },
                cancellationToken: ct);
            foreach (var item in batch)
                if (item.Subscription is { } s && InFamily(s)) subs.Add(s);
            if (batch.Count < PageSize) return (subs, false);
        }

        return (subs, true);
    }

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription ?? throw Unreadable("subscription");
    }

    /// <summary>Invariant: switch/cancel only touch a subscription of the caller's own customer. Anything else is a 404.</summary>
    private async Task<Subscription> RequireOwned(SubscriptionCaller caller, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
        var customer = await FindCustomer(caller.UserKey, ct) ?? throw notFound;
        Subscription sub;
        try
        {
            sub = await ReadSubscription(subscriptionId, ct);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw notFound;
        }

        var mine = sub.Customer?.Id == customer.Id
                   || string.Equals(sub.Customer?.Reference, caller.UserKey, StringComparison.OrdinalIgnoreCase);
        if (!mine || !InFamily(sub)) throw notFound;
        return sub;
    }

    // ---------------------------------------------------------------- helpers

    private bool InFamily(Subscription s)
    {
        var family = s.Product?.ProductFamily?.Handle;
        return family is null || string.Equals(family, _family, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameHandle(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsLive(Subscription s) =>
        s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static bool IsCanceled(Subscription s) => s.State == SubscriptionState.Canceled;

    private static SubscriptionException Unreadable(string what) =>
        new(SubscriptionFailure.Upstream, $"The billing system returned an unreadable {what} response.");

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.ToString(),
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.ToString(),
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    // ---------------------------------------------------------------- budget + error translation

    /// <summary>A read: the request's own abort also stops it.</summary>
    private Task<T> Read<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> body) =>
        Guard(requestAborted, async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            cts.CancelAfter(Budget);
            return await body(cts.Token);
        });

    /// <summary>A write: runs on the budget alone, so a hang-up never cuts a write Maxio may be carrying out.</summary>
    private Task<T> Write<T>(Func<CancellationToken, Task<T>> body) =>
        Guard(CancellationToken.None, async () =>
        {
            using var cts = new CancellationTokenSource(Budget);
            return await body(cts.Token);
        });

    private async Task<T> Guard<T>(CancellationToken callerToken, Func<Task<T>> body)
    {
        try
        {
            return await body();
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio call exceeded the {Budget} request budget", Budget);
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The billing system did not answer in time.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out ({Timeout})", ex.Timeout);
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable");
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The billing system is not available.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The billing system returned an unreadable response.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
    }

    private SubscriptionException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        switch (status)
        {
            case 401:
            case 403:
                _logger.LogError(ex, "Maxio rejected our credentials (HTTP {Status})", status);
                return new(SubscriptionFailure.Upstream, "The billing system is not available.", ex);
            case 404:
                _logger.LogWarning("Maxio answered 404: {Call}", ex.Message);
                return new(SubscriptionFailure.NotFound, "Not found.", ex);
            case 429:
                _logger.LogWarning(ex, "Maxio rate limit reached");
                return new(SubscriptionFailure.Throttled, "The billing system is busy; please retry shortly.", ex);
            case 422:
            case 400:
                var detail = Describe(ex);
                _logger.LogWarning("Maxio rejected the request (HTTP {Status}): {Detail}", status, detail);
                return new(SubscriptionFailure.Rejected, detail, ex);
            default:
                _logger.LogError(ex, "Maxio error (HTTP {Status})", status);
                return new(SubscriptionFailure.Upstream, "The billing system could not process the request.", ex);
        }
    }

    private static string Describe(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l):
                errors = l.Errors;
                break;
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l):
                errors = l.Errors;
                break;
        }

        return errors is { Count: > 0 }
            ? "The billing system rejected the request: " + string.Join("; ", errors)
            : "The billing system rejected the request.";
    }
}
