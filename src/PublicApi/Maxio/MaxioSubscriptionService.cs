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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Fronts the Maxio SDK. Every SDK call of an operation shares one total deadline; every write is sent once
/// (retries off) and settled by a proving read when its outcome is unknown.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    private static readonly string[] EndedStates = ["canceled", "expired", "failed_to_create", "trial_ended"];

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _familyId;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _familyId = "handle:" + settings.Value.ProductFamilyHandle;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) =>
        Bounded(ct, linkToCaller: true, token => ListPlansCore(token));

    private async Task<PlanListResult> ListPlansCore(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = _familyId,
                        Page = page,
                        PerPage = PER_PAGE,
                    }, cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw Translate(ex);
            }

            foreach (var item in items)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null) continue;
                plans.Add(new PlanDto(p.Handle, p.Name ?? p.Handle, p.PriceInCents ?? 0, p.Interval, p.IntervalUnit?.Value));
            }

            if (items.Count < PER_PAGE) break;
            if (page >= MAX_PAGES) { truncated = true; break; }
        }
        return new PlanListResult(plans, truncated);
    }

    private async Task EnsureKnownPlan(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var listing = await ListPlansCore(ct);
        if (listing.Plans.Any(p => p.Handle == planHandle)) return;
        if (listing.Truncated)
            throw new SubscriptionException(503, "The plan catalog is too large to validate the requested plan.");
        throw new SubscriptionException(422, $"'{planHandle}' is not an available plan.");
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Bounded(ct, linkToCaller: false, async token =>
        {
            await EnsureKnownPlan(planHandle, token);
            var reference = CustomerReference(userName);
            return await Turn(reference, async () =>
            {
                var customerId = await EnsureCustomer(reference, userName, token);

                var existing = FindLive(await ListSubscriptions(customerId, token), planHandle);
                if (existing is not null)
                {
                    _logger.LogInformation("Subscribe repeat: subscription {SubscriptionId} on {Plan}", existing.Id, planHandle);
                    return Map(existing);
                }

                try
                {
                    var created = await _client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    // No card is captured (plans do not require one): the balance is invoiced.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        }, SendOnce, token);
                    var sub = created.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
                    _logger.LogInformation("Subscribed: subscription {SubscriptionId} on {Plan}", sub.Id, planHandle);
                    return Map(sub);
                }
                catch (SdkConnectionException ex)
                {
                    var found = FindLive(await ListSubscriptions(customerId, token), planHandle);
                    if (found is not null) return Map(found);
                    throw Unknown(ex);
                }
                catch (ApiException<CreateSubscriptionError> ex)
                {
                    throw Translate(ex);
                }
            }, token);
        });

    // ---------------------------------------------------------------- my subscriptions

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Bounded(ct, linkToCaller: true, async token =>
        {
            var customerId = await FindCustomerId(CustomerReference(userName), token);
            if (customerId is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptions(customerId.Value, token);
            return subs.Select(Map).ToList();
        });

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Bounded(ct, linkToCaller: false, async token =>
        {
            await EnsureKnownPlan(planHandle, token);
            return await Turn("sub:" + subscriptionId, async () =>
            {
                var current = await ReadOwned(userName, subscriptionId, token);
                if (current.Product?.Handle == planHandle && IsLive(current)) return Map(current);

                try
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                            },
                        }, SendOnce, token);
                    var sub = migrated.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
                    _logger.LogInformation("Switched subscription {SubscriptionId} to {Plan}", subscriptionId, planHandle);
                    return Map(sub);
                }
                catch (SdkConnectionException ex)
                {
                    var after = await ReadOwned(userName, subscriptionId, token);
                    if (after.Product?.Handle == planHandle && IsLive(after)) return Map(after);
                    throw Unknown(ex);
                }
                catch (ApiException<MigrateSubscriptionProductError> ex)
                {
                    throw Translate(ex);
                }
            }, token);
        });

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Bounded(ct, linkToCaller: false, token =>
            Turn("sub:" + subscriptionId, async () =>
            {
                var current = await ReadOwned(userName, subscriptionId, token);
                if (!IsLive(current)) return Map(current);

                try
                {
                    var canceled = await _client.SubscriptionStatus.CancelSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                        }, SendOnce, token);
                    var sub = canceled.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
                    _logger.LogInformation("Canceled subscription {SubscriptionId}", subscriptionId);
                    return Map(sub);
                }
                catch (SdkConnectionException ex)
                {
                    var after = await ReadOwned(userName, subscriptionId, token);
                    if (!IsLive(after)) return Map(after);
                    throw Unknown(ex);
                }
                catch (ApiException<CancelSubscriptionError> ex)
                {
                    // A concurrent cancel from elsewhere: the record already in the target state is the answer.
                    var after = await ReadOwned(userName, subscriptionId, token);
                    if (!IsLive(after)) return Map(after);
                    throw Translate(ex);
                }
            }, token));

    // ---------------------------------------------------------------- customer helpers

    internal static string CustomerReference(string userName) => "eshop-user:" + userName.Trim().ToLowerInvariant();

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return found.Customer.Id;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(string reference, string userName, CancellationToken ct)
    {
        var id = await FindCustomerId(reference, ct);
        if (id is not null) return id.Value;

        var (first, last) = SplitName(userName);
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = last,
                            Email = userName.Trim(),
                            Reference = reference,
                        },
                    },
                }, SendOnce, ct);
            return created.Customer.Id ?? throw new SubscriptionException(502, "Maxio returned a customer without an id.");
        }
        catch (Exception ex) when (ex is SdkConnectionException or ApiException<CreateCustomerError>)
        {
            // Dropped call, or a refusal saying it exists (another instance won the race): read once more.
            var after = await FindCustomerId(reference, ct);
            if (after is not null) return after.Value;
            if (ex is ApiException<CreateCustomerError> api) throw Translate(api);
            throw Unknown(ex);
        }
    }

    private static (string First, string Last) SplitName(string userName)
    {
        var local = userName.Split('@')[0];
        var parts = local.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        if (parts.Length == 0) return ("Shopper", "Customer");
        return (Cap(parts[0]), parts.Length > 1 ? Cap(string.Join(' ', parts.Skip(1))) : "Customer");
    }

    private async Task<IReadOnlyList<MaxioAdvancedBilling.Models.Subscription>> ListSubscriptions(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    /// <summary>Reads a subscription; one that is missing or not the caller's is answered 404 either way (fail closed).</summary>
    private async Task<MaxioAdvancedBilling.Models.Subscription> ReadOwned(string userName, int subscriptionId, CancellationToken ct)
    {
        MaxioAdvancedBilling.Models.Subscription? sub;
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct);
            sub = response.Subscription;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new SubscriptionException(404, "Subscription not found.", ex);
        }

        var owner = sub?.Customer?.Reference;
        if (sub is null || owner is null || !string.Equals(owner, CustomerReference(userName), StringComparison.Ordinal))
            throw new SubscriptionException(404, "Subscription not found.");
        return sub;
    }

    // ---------------------------------------------------------------- mapping / state

    private static bool IsLive(MaxioAdvancedBilling.Models.Subscription s) =>
        s.State is null || !EndedStates.Contains(s.State.Value);

    private static MaxioAdvancedBilling.Models.Subscription? FindLive(
        IEnumerable<MaxioAdvancedBilling.Models.Subscription> subs, string planHandle) =>
        subs.FirstOrDefault(s => s.Product?.Handle == planHandle && IsLive(s));

    private static SubscriptionDto Map(MaxioAdvancedBilling.Models.Subscription s) =>
        new(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents ?? s.Product?.PriceInCents,
            s.State?.Value, s.NextAssessmentAt, s.CurrentPeriodEndsAt);

    // ---------------------------------------------------------------- plumbing

    private async Task<T> Turn<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    /// <summary>One total budget per operation. Reads stop with the caller; writes run on the budget alone.</summary>
    private async Task<T> Bounded<T>(CancellationToken callerToken, bool linkToCaller, Func<CancellationToken, Task<T>> call)
    {
        using var cts = linkToCaller
            ? CancellationTokenSource.CreateLinkedTokenSource(callerToken)
            : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested || !linkToCaller)
        {
            throw new SubscriptionException(504, "The billing system did not answer in time; the outcome may be unknown.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new SubscriptionException(502, "The billing system is unavailable.", ex);
        }
    }

    private SubscriptionException Unknown(Exception ex)
    {
        _logger.LogError(ex, "Maxio write outcome unknown");
        return new SubscriptionException(504, "The outcome of the request is unknown; please check your subscriptions.", ex);
    }

    /// <summary>Maps a Maxio refusal: the caller's own mistakes keep their 4xx, our credentials/quota and unknowns are 5xx.</summary>
    private SubscriptionException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        string? detail = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m):
                detail = string.Join("; ", m.Errors); break;
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m):
                detail = string.Join("; ", m.Errors); break;
            case ApiException<RawError> e:
                detail = null; break;
        }
        _logger.LogWarning("Maxio refused {Method} with HTTP {Status}: {Detail}", ex.Method, status, detail);

        return status switch
        {
            401 or 403 => new SubscriptionException(502, "The billing system is unavailable.", ex),
            429 => new SubscriptionException(503, "The billing system is temporarily unavailable.", ex),
            404 => new SubscriptionException(404, "Not found.", ex),
            >= 400 and < 500 => new SubscriptionException(status == 422 ? 422 : 400,
                detail ?? "The billing system rejected the request.", ex),
            _ => new SubscriptionException(502, "The billing system failed to process the request.", ex),
        };
    }
}
