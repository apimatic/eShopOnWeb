using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioModels = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription capability on top of Maxio Advanced Billing (system of record).
/// Holds no local state: every repeat / race / dropped call is settled by reading what Maxio holds.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 10;
    private const int SuspectedCapCount = 200;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(60);

    // Every write (each non-GET call) passes this so the SDK never resends it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    // Reads keep client retries, but capped so the whole request stays inside RequestBudget.
    private static readonly RequestOptions ReadOpts = new() { MaxRetries = 1 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly KeyedLock _userLock = new();
    private readonly SemaphoreSlim _maxioGate = new(4, 4); // Maxio asks for modest concurrency.

    public SubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(RequestBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        try
        {
            return await ReadPlansAsync(linked.Token);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex, "listing plans");
        }
    }

    private async Task<(List<PlanDto> Plans, bool Truncated)> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages)
            {
                truncated = true;
                break;
            }

            IReadOnlyList<MaxioModels.ProductResponse> batch;
            try
            {
                batch = await Gated(() => _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                        Page = page,
                        PerPage = PageSize,
                    },
                    ReadOpts,
                    ct), ct);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new SubscriptionException(502, "The configured product family does not exist in the billing system.", ex);
            }

            foreach (var item in batch)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return (plans, truncated);
    }

    /// <summary>Invariant: a plan handle a caller supplies must be one the family offers (read live, not cached).</summary>
    private async Task EnsurePlanOfferedAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionException(400, "planHandle is required.");
        }

        var (plans, truncated) = await ReadPlansAsync(ct);
        if (plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
        {
            return;
        }

        if (truncated)
        {
            throw new SubscriptionException(503, "The list of plans could not be read completely; try again later.");
        }

        throw new SubscriptionException(400, $"'{planHandle}' is not a plan offered by this shop.");
    }

    // -------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        using var budget = new CancellationTokenSource(RequestBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var read = linked.Token;
        var write = budget.Token; // a caller hang-up must never cut a write the provider may be carrying out
        try
        {
            using var _ = await _userLock.AcquireAsync(reference, read);

            await EnsurePlanOfferedAsync(planHandle, read);

            var customerId = await EnsureCustomerAsync(userName, reference, read, write);

            var live = await ListLiveAsync(customerId, read);
            var existing = live.FirstOrDefault(s => HasPlan(s, planHandle));
            if (existing is not null)
            {
                _logger.LogInformation("subscribe: reused existing subscription {SubscriptionId} for customer {CustomerId}", existing.Id, customerId);
                return await ConfirmAsync(existing, read);
            }

            if (live.Count > 0)
            {
                throw new SubscriptionException(409,
                    "You already hold a subscription to a different plan; use the switch endpoint to change plans.");
            }

            MaxioModels.Subscription created;
            try
            {
                var response = await Gated(() => _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new MaxioModels.CreateSubscriptionRequest
                        {
                            Subscription = new MaxioModels.CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // No card is captured by this API: the plan is billed by invoice (remittance).
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                            },
                        },
                    },
                    SendOnce,
                    write), write);
                created = response.Subscription
                    ?? throw new SubscriptionException(502, "The billing system returned no subscription.");
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                // Outcome unknown (dropped, timed out, refused as existing/in progress): settle by reading.
                _logger.LogWarning(ex, "subscribe: create outcome unknown for customer {CustomerId}; settling by read", customerId);
                var after = await SettleListAsync(customerId, ex);
                var settled = after.FirstOrDefault(s => HasPlan(s, planHandle));
                if (settled is null)
                {
                    throw Unknown(ex, "subscribing");
                }

                return await ConfirmAsync(settled, read);
            }

            _logger.LogInformation("subscribe: created subscription {SubscriptionId} for customer {CustomerId}", created.Id, customerId);
            return await ConfirmAsync(created, read);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex, "subscribing");
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, string reference, CancellationToken read, CancellationToken write)
    {
        var existing = await TryReadCustomerAsync(reference, read);
        if (existing is not null)
        {
            return existing.Value;
        }

        var (first, last) = NamesFor(userName);
        try
        {
            var response = await Gated(() => _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new MaxioModels.CreateCustomerRequest
                    {
                        Customer = new MaxioModels.CreateCustomer
                        {
                            FirstName = first,
                            LastName = last,
                            Email = userName,
                            Reference = reference,
                        },
                    },
                },
                SendOnce,
                write), write);
            var id = response.Customer.Id
                ?? throw new SubscriptionException(502, "The billing system returned a customer without an id.");
            _logger.LogInformation("customer created: {CustomerId}", id);
            return id;
        }
        catch (Exception ex) when (IsAmbiguous(ex))
        {
            _logger.LogWarning(ex, "customer create outcome unknown; settling by reference lookup");
            int? found;
            try
            {
                found = await TryReadCustomerAsync(reference, write);
            }
            catch (SdkException)
            {
                throw Unknown(ex, "creating the customer");
            }

            return found ?? throw Unknown(ex, "creating the customer");
        }
    }

    private async Task<int?> TryReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Gated(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                ReadOpts,
                ct), ct);
            return response.Customer.Id;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ------------------------------------------------------------ my subs

    public async Task<(IReadOnlyList<SubscriptionDto> Subscriptions, bool Truncated)> ListMineAsync(string userName, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        using var budget = new CancellationTokenSource(RequestBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        try
        {
            var customerId = await TryReadCustomerAsync(reference, linked.Token);
            if (customerId is null)
            {
                return (Array.Empty<SubscriptionDto>(), false);
            }

            var all = await ListCustomerSubscriptionsAsync(customerId.Value, linked.Token);
            var mine = all.Where(InFamily).Select(Map).ToList();
            return (mine, all.Count >= SuspectedCapCount);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex, "listing subscriptions");
        }
    }

    // ----------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        using var budget = new CancellationTokenSource(RequestBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var read = linked.Token;
        var write = budget.Token;
        try
        {
            using var _ = await _userLock.AcquireAsync(reference, read);

            await EnsurePlanOfferedAsync(planHandle, read);
            var current = await OwnedSubscriptionAsync(reference, subscriptionId, read);

            if (!IsLive(current))
            {
                throw new SubscriptionException(409, "The subscription is not active and cannot be switched.");
            }

            if (HasPlan(current, planHandle))
            {
                return await ConfirmAsync(current, read);
            }

            try
            {
                await Gated(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new MaxioModels.SubscriptionProductMigrationRequest
                        {
                            Migration = new MaxioModels.SubscriptionProductMigration
                            {
                                ProductHandle = planHandle,
                                PreservePeriod = true,
                            },
                        },
                    },
                    SendOnce,
                    write), write);
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                _logger.LogWarning(ex, "switch: outcome unknown for subscription {SubscriptionId}; settling by read", subscriptionId);
                var after = await SettleReadAsync(subscriptionId, ex);
                if (!HasPlan(after, planHandle))
                {
                    throw Unknown(ex, "switching plans");
                }
            }

            var confirmed = await ReadSubscriptionAsync(subscriptionId, read);
            _logger.LogInformation("switch: subscription {SubscriptionId} now on {Plan}", subscriptionId, confirmed.Product?.Handle);
            return Map(confirmed);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex, "switching plans");
        }
    }

    // ----------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        using var budget = new CancellationTokenSource(RequestBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var read = linked.Token;
        var write = budget.Token;
        try
        {
            using var _ = await _userLock.AcquireAsync(reference, read);

            var current = await OwnedSubscriptionAsync(reference, subscriptionId, read);
            if (!IsLive(current))
            {
                return Map(current);
            }

            try
            {
                await Gated(() => _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                    },
                    SendOnce,
                    write), write);
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                _logger.LogWarning(ex, "cancel: outcome unknown for subscription {SubscriptionId}; settling by read", subscriptionId);
                var after = await SettleReadAsync(subscriptionId, ex);
                if (IsLive(after))
                {
                    throw Unknown(ex, "cancelling");
                }
            }

            var confirmed = await ReadSubscriptionAsync(subscriptionId, read);
            _logger.LogInformation("cancel: subscription {SubscriptionId} is {State}", subscriptionId, confirmed.State?.Value);
            return Map(confirmed);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex, "cancelling");
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Invariant: a subscription id may only be touched by the shopper whose Maxio customer owns it
    /// (and within the configured family). Anything else answers exactly like an unknown id.
    /// </summary>
    private async Task<MaxioModels.Subscription> OwnedSubscriptionAsync(string reference, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(404, "Subscription not found.");
        var customerId = await TryReadCustomerAsync(reference, ct) ?? throw notFound;
        MaxioModels.Subscription sub;
        try
        {
            sub = await ReadSubscriptionAsync(subscriptionId, ct);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw notFound;
        }

        if (sub.Customer?.Id != customerId || !InFamily(sub))
        {
            throw notFound;
        }

        return sub;
    }

    private async Task<MaxioModels.Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await Gated(() => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            ReadOpts,
            ct), ct);
        return response.Subscription ?? throw new SubscriptionException(502, "The billing system returned no subscription.");
    }

    private async Task<SubscriptionDto> ConfirmAsync(MaxioModels.Subscription sub, CancellationToken ct)
    {
        // A write response may omit billing data; confirm from the live record, falling back to what we have.
        if (sub.Id is int id)
        {
            try
            {
                return Map(await ReadSubscriptionAsync(id, ct));
            }
            catch (SdkException ex)
            {
                _logger.LogWarning(ex, "confirm read failed for subscription {SubscriptionId}; returning write response", id);
            }
        }

        return Map(sub);
    }

    private async Task<List<MaxioModels.Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var response = await Gated(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            ReadOpts,
            ct), ct);
        return response.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<List<MaxioModels.Subscription>> ListLiveAsync(int customerId, CancellationToken ct)
        => (await ListCustomerSubscriptionsAsync(customerId, ct)).Where(s => InFamily(s) && IsLive(s)).ToList();

    // Settle reads run on the write budget (not the caller's abort token) so a hang-up cannot hide the outcome.
    private async Task<List<MaxioModels.Subscription>> SettleListAsync(int customerId, Exception original)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            return await ListLiveAsync(customerId, cts.Token);
        }
        catch (SdkException)
        {
            throw Unknown(original, "confirming the result");
        }
    }

    private async Task<MaxioModels.Subscription> SettleReadAsync(int subscriptionId, Exception original)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            return await ReadSubscriptionAsync(subscriptionId, cts.Token);
        }
        catch (SdkException)
        {
            throw Unknown(original, "confirming the result");
        }
    }

    private async Task<T> Gated<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await _maxioGate.WaitAsync(ct);
        try
        {
            return await call();
        }
        finally
        {
            _maxioGate.Release();
        }
    }

    private bool InFamily(MaxioModels.Subscription s)
    {
        var family = s.Product?.ProductFamily?.Handle;
        return family is null || string.Equals(family, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasPlan(MaxioModels.Subscription s, string handle)
        => string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static bool IsLive(MaxioModels.Subscription s)
    {
        var state = s.State;
        return state is null
            || !(state == SubscriptionState.Canceled || state == SubscriptionState.Expired || state == SubscriptionState.FailedToCreate);
    }

    private static SubscriptionDto Map(MaxioModels.Subscription s)
    {
        var price = s.Product?.PriceInCents ?? s.ProductPriceInCents;
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value,
            IsActive = IsLive(s),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = price,
            Price = price.HasValue ? price.Value / 100m : null,
            Interval = s.Product?.Interval,
            IntervalUnit = s.Product?.IntervalUnit?.Value,
            NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }

    /// <summary>The Maxio customer reference: opaque, deterministic, derived server-side from the identity.</summary>
    private static string ReferenceFor(string userName)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return "eshop-" + Convert.ToHexString(bytes)[..32].ToLowerInvariant();
    }

    private static (string First, string Last) NamesFor(string userName)
    {
        var at = userName.IndexOf('@');
        var local = at > 0 ? userName[..at] : userName;
        return (string.IsNullOrWhiteSpace(local) ? "Shopper" : local, "Shopper");
    }

    /// <summary>Outcome unknown (or refused as already existing / in progress): settle with a read, never a second send.</summary>
    private static bool IsAmbiguous(Exception ex) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ResponseDeserializationException r => (int)r.StatusCode is >= 200 and < 300 || (int)r.StatusCode >= 500,
        ApiException a => a.StatusCode == HttpStatusCode.Conflict
            || a.StatusCode == HttpStatusCode.UnprocessableEntity
            || (int)a.StatusCode >= 500,
        _ => false,
    };

    private SubscriptionException Unknown(Exception inner, string what)
        => inner is ApiException { StatusCode: < HttpStatusCode.InternalServerError } and not ResponseDeserializationException
            ? Translate(inner, what) // a plain 4xx refusal that the settle read did not contradict stands
            : new(504, $"The outcome of {what} could not be confirmed. It is safe to repeat the same request.", inner);

    private SubscriptionException Translate(Exception ex, string what)
    {
        switch (ex)
        {
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected while {What}", what);
                return new SubscriptionException(502, "The billing system is unavailable.", ex);
            case ApiException api:
                var detail = Detail(api);
                if (api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                {
                    _logger.LogError(ex, "Maxio refused our call ({Status}) while {What}", (int)api.StatusCode, what);
                    return new SubscriptionException(502, "The billing system is unavailable.", ex);
                }

                _logger.LogWarning("Maxio answered {Status} while {What}: {Detail}", (int)api.StatusCode, what, detail);
                if (api.StatusCode == HttpStatusCode.NotFound)
                {
                    return new SubscriptionException(404, "Not found.", ex);
                }

                if ((int)api.StatusCode is >= 400 and < 500)
                {
                    return new SubscriptionException(api.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict ? (int)api.StatusCode : 400,
                        string.IsNullOrEmpty(detail) ? "The billing system rejected the request." : detail, ex);
                }

                return new SubscriptionException(502, "The billing system failed to process the request.", ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio timed out while {What}", what);
                return new SubscriptionException(504, "The billing system did not answer in time.", ex);
            default:
                _logger.LogError(ex, "Maxio call failed while {What}", what);
                return new SubscriptionException(502, "The billing system is unreachable.", ex);
        }
    }

    private static string? Detail(ApiException ex) => ex switch
    {
        ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e
            when e.Error.TryGetErrorListResponseModel(out var l) => string.Join("; ", l.Errors),
        ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> e
            when e.Error.TryGetErrorListResponseModel(out var l) => string.Join("; ", l.Errors),
        _ => null,
    };
}
