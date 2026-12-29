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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing against Maxio Advanced Billing (system of record).
/// Reads use the client's retries; every write is sent exactly once (retries off) and an error answer stands.
/// Repeat-able writes (customer, subscribe, switch, cancel) read first and treat an already-done record as success.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 10;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

    /// <summary>Shared by every write (each non-GET call): the SDK never resends it.</summary>
    internal static readonly RequestOptions SendOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(30) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    // Fixed set of locks picked by the key's hash: nothing is kept per user.
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) =>
        Run(ct, write: false, async t =>
        {
            var (plans, truncated) = await FetchOfferedPlans(t);
            return new PlanListResult(plans.Select(ToPlanDto).ToList(), truncated);
        });

    private async Task<(List<Product> Plans, bool Truncated)> FetchOfferedPlans(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                    Page = page,
                    PerPage = PER_PAGE,
                }, cancellationToken: ct);

            plans.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle)));
            if (batch.Count < PER_PAGE)
            {
                return (plans, false);
            }
        }
        return (plans, true);
    }

    /// <summary>The offered set is the only legal set of plan handles; a truncated catalog cannot validate anything.</summary>
    private async Task<Product> RequireOfferedPlan(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionException(400, "A plan handle is required.");
        }
        var (plans, truncated) = await FetchOfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (truncated)
            {
                throw new SubscriptionException(503, "The plan catalog is temporarily unavailable.");
            }
            throw new SubscriptionException(400, $"'{planHandle}' is not an available plan.");
        }
        return plan;
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(Caller caller, string planHandle, CancellationToken ct) =>
        Run(ct, write: true, t => Locked(caller.Reference, t, async () =>
        {
            await RequireOfferedPlan(planHandle, t);

            var customerId = await EnsureCustomer(caller, t);

            // Repeat read: the caller already holds a live subscription on this plan.
            var (subs, truncated) = await FetchSubscriptions(customerId, t);
            var existing = subs.FirstOrDefault(s => IsOwnedBy(s, caller.Reference) && IsLive(s) &&
                string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal));
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe is a repeat: subscription {SubscriptionId} already live on plan {Plan}", existing.Id, planHandle);
                return ToDto(existing);
            }
            if (truncated)
            {
                throw new SubscriptionException(503, "Could not determine existing subscriptions; try again later.");
            }

            var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription { ProductHandle = planHandle, CustomerId = customerId, PaymentCollectionMethod = CollectionMethod.Remittance },
                },
            }, requestOptions: SendOnce, cancellationToken: t);

            var sub = created.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription; outcome unknown, check my-subscriptions.");
            _logger.LogInformation("Created subscription {SubscriptionId} on plan {Plan}", sub.Id, planHandle);
            return ToDto(sub);
        }));

    private async Task<int> EnsureCustomer(Caller caller, CancellationToken ct)
    {
        var existing = await FindCustomer(caller.Reference, ct);
        if (existing is not null)
        {
            return existing.Value;
        }

        if (string.IsNullOrWhiteSpace(caller.Email))
        {
            throw new SubscriptionException(422, "No email address is on file for this account.");
        }

        var local = caller.Email.Split('@')[0];
        var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    LastName = "eShopOnWeb",
                    Email = caller.Email,
                    Reference = caller.Reference,
                },
            },
        }, requestOptions: SendOnce, cancellationToken: ct);

        var id = created.Customer.Id ?? throw new SubscriptionException(502, "Maxio returned no customer id; outcome unknown.");
        _logger.LogInformation("Created Maxio customer {CustomerId}", id);
        return id;
    }

    /// <summary>Only a 404 answer means "no such customer"; everything else is an error, never a miss.</summary>
    private async Task<int?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- my subscriptions

    public Task<SubscriptionListResult> ListMySubscriptionsAsync(string reference, CancellationToken ct) =>
        Run(ct, write: false, async t =>
        {
            var customerId = await FindCustomer(reference, t);
            if (customerId is null)
            {
                return new SubscriptionListResult(Array.Empty<SubscriptionDto>(), false);
            }
            var (subs, truncated) = await FetchSubscriptions(customerId.Value, t);
            return new SubscriptionListResult(subs.Where(s => IsOwnedBy(s, reference)).Select(ToDto).ToList(), truncated);
        });

    private async Task<(List<Subscription> Subs, bool Truncated)> FetchSubscriptions(int customerId, CancellationToken ct)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PER_PAGE }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Subscription).Where(s => s is not null)!);
            if (batch.Count < PER_PAGE)
            {
                return (all, false);
            }
        }
        return (all, true);
    }

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchPlanAsync(string reference, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run(ct, write: true, t => Locked(reference, t, async () =>
        {
            var sub = await ReadOwned(reference, subscriptionId, t);
            await RequireOfferedPlan(planHandle, t);

            // Repeat read: already on the requested plan and still live.
            if (IsLive(sub) && string.Equals(sub.Product?.Handle, planHandle, StringComparison.Ordinal))
            {
                return ToDto(sub);
            }
            if (!(Is(sub.State, SubscriptionState.Active) || Is(sub.State, SubscriptionState.Trialing)))
            {
                throw new SubscriptionException(409, "Only an active subscription can switch plans.");
            }

            var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = subscriptionId,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                },
            }, requestOptions: SendOnce, cancellationToken: t);

            var result = migrated.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription; outcome unknown, check my-subscriptions.");
            _logger.LogInformation("Switched subscription {SubscriptionId} to plan {Plan}", subscriptionId, planHandle);
            return ToDto(result);
        }));

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string reference, int subscriptionId, CancellationToken ct) =>
        Run(ct, write: true, t => Locked(reference, t, async () =>
        {
            var sub = await ReadOwned(reference, subscriptionId, t);

            // Repeat read: already out of service.
            if (Is(sub.State, SubscriptionState.Canceled) || Is(sub.State, SubscriptionState.Expired))
            {
                return ToDto(sub);
            }

            var canceled = await _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, requestOptions: SendOnce, cancellationToken: t);

            var result = canceled.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription; outcome unknown, check my-subscriptions.");
            _logger.LogInformation("Canceled subscription {SubscriptionId}", subscriptionId);
            return ToDto(result);
        }));

    // ---------------------------------------------------------------- helpers

    /// <summary>Reads the subscription and fails closed (404) unless it belongs to the caller.</summary>
    private async Task<Subscription> ReadOwned(string reference, int subscriptionId, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            sub = null;
        }
        if (sub is null || !IsOwnedBy(sub, reference))
        {
            throw new SubscriptionException(404, "Subscription not found.");
        }
        return sub;
    }

    private static bool IsOwnedBy(Subscription s, string reference) =>
        s.Customer?.Reference is { } r && string.Equals(r, reference, StringComparison.Ordinal);

    private static bool Is(SubscriptionState? state, SubscriptionState expected) => state is not null && state.Equals(expected);

    private static bool IsLive(Subscription s) =>
        s.State is not null && !Is(s.State, SubscriptionState.Canceled) && !Is(s.State, SubscriptionState.Expired) && !Is(s.State, SubscriptionState.FailedToCreate);

    private static decimal? Dollars(long? cents) => cents is null ? null : cents.Value / 100m;

    private static PlanDto ToPlanDto(Product p) =>
        new(p.Handle!, p.Name ?? p.Handle!, p.PriceInCents, Dollars(p.PriceInCents), p.Interval, p.IntervalUnit?.ToString(), p.Description);

    private static SubscriptionDto ToDto(Subscription s) =>
        new(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, Dollars(s.ProductPriceInCents),
            s.State?.ToString(), s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CanceledAt);

    private async Task<T> Locked<T>(string key, CancellationToken ct, Func<Task<T>> work)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try
        {
            return await work();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The one place a call budget is enforced and SDK failures become <see cref="SubscriptionException"/>.
    /// A write runs on the budget alone (a hang-up never cuts it after Maxio may have acted); a read also stops with the request.
    /// </summary>
    private async Task<T> Run<T>(CancellationToken callerToken, bool write, Func<CancellationToken, Task<T>> work)
    {
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(write ? WriteBudget : ReadBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!write && callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogError(ex, "Maxio call budget exceeded");
            throw new SubscriptionException(504, write ? "Timed out; the outcome is unknown. Check my-subscriptions and retry." : "Timed out talking to the billing system.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex, write);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timeout");
            throw new SubscriptionException(504, write ? "Timed out; the outcome is unknown. Check my-subscriptions and retry." : "Timed out talking to the billing system.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(502, write ? "Billing system unreachable; the outcome is unknown. Check my-subscriptions and retry." : "Billing system unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new SubscriptionException(502, "Billing system unavailable.", ex);
        }
    }

    private SubscriptionException Translate(ApiException ex, bool write)
    {
        var status = (int)ex.StatusCode;
        var detail = Detail(ex);

        if (status is >= 200 and < 300 || status >= 500)
        {
            _logger.LogError(ex, "Maxio answered {Status}", status);
            return new SubscriptionException(502, write ? "Billing system error; the outcome is unknown. Check my-subscriptions and retry." : "Billing system error.", ex);
        }
        if (status is 401 or 403)
        {
            _logger.LogError(ex, "Maxio rejected our credentials ({Status})", status);
            return new SubscriptionException(502, "Billing system unavailable.", ex);
        }
        if (status == 429)
        {
            _logger.LogWarning("Maxio rate limit reached");
            return new SubscriptionException(503, "Temporarily unavailable, retry shortly.", ex);
        }
        _logger.LogWarning("Maxio refused the request with {Status}: {Detail}", status, detail);
        return new SubscriptionException(status, detail ?? "The billing system refused the request.", ex);
    }

    private static string? Detail(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e:
                e.Error.TryGetErrorListResponseModel(out var l1);
                errors = l1?.Errors;
                break;
            case ApiException<MigrateSubscriptionProductError> e:
                e.Error.TryGetErrorListResponseModel(out var l2);
                errors = l2?.Errors;
                break;
        }
        return errors is { Count: > 0 } ? string.Join("; ", errors) : null;
    }
}
