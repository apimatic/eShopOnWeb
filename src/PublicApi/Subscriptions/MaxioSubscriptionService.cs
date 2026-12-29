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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Maxio Advanced Billing is the system of record: this service keeps no state of its own.
/// The Maxio customer is linked to the eShopOnWeb user through the customer "reference".
/// </summary>
public class MaxioSubscriptionService
{
    private const int MaxPlanPages = 10;
    private const int PlanPageSize = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);

    // Writes are sent exactly once; reconciliation is by reading, never by resending.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    // States that mean "the subscription holds the plan right now".
    private static readonly HashSet<string> ActiveStates = new(StringComparer.Ordinal) { "active", "trialing" };
    // States that mean "over": free to subscribe again; cancel is a no-op success.
    private static readonly HashSet<string> EndedStates = new(StringComparer.Ordinal)
        { "canceled", "expired", "failed_to_create", "trial_ended", "unpaid" };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly KeyedTurns _turns;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioSettings> settings,
        KeyedTurns turns,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _userManager = userManager;
        _settings = settings.Value;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Guard(async token =>
        {
            var (plans, truncated) = await LoadPlansAsync(token);
            return new PlanList(plans.Select(ToDto).ToList(), truncated);
        }, ct, write: false);

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionOutcome> SubscribeAsync(string? userName, string? planHandle, CancellationToken ct) =>
        Guard(async token =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionFailureException(422, "A plan handle is required.");
            var handle = planHandle.Trim();

            var user = await ResolveUserAsync(userName);
            var reference = user.Id;

            return await _turns.RunAsync(reference, async () =>
            {
                await RequirePlanAsync(handle, token);

                var customerId = await EnsureCustomerAsync(user, token);

                var live = await LiveFamilySubscriptionsAsync(customerId, token);
                var held = live.FirstOrDefault(s => Handle(s) == handle);
                if (held != null)
                {
                    _logger.LogInformation("Subscribe: reusing live subscription {SubscriptionId} for {Reference}", held.Id, reference);
                    return new SubscriptionOutcome(ToDto(held), true);
                }
                if (live.Count > 0)
                    throw new SubscriptionFailureException(409,
                        "You already hold a subscription in this product family. Switch it to the new plan instead.");

                Subscription? created = null;
                try
                {
                    var response = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = handle,
                                    CustomerId = customerId,
                                    // Invoice-style collection: the plans do not require a payment method,
                                    // so no card is captured; Maxio invoices the subscriber instead.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        },
                        SendOnce,
                        WriteToken());
                    created = response.Subscription;
                }
                catch (ApiException<CreateSubscriptionError> ex)
                {
                    throw ex.Error.Match(
                        onErrorListResponseModel: e => new SubscriptionFailureException(422, "Maxio refused the subscription.", e.Errors.ToList(), ex),
                        otherwise: raw => Translate(ex));
                }
                catch (Exception ex) when (IsAmbiguous(ex))
                {
                    // the write may have landed: read once more
                    var again = (await LiveFamilySubscriptionsAsync(customerId, token)).FirstOrDefault(s => Handle(s) == handle);
                    if (again == null) throw;
                    _logger.LogWarning("Subscribe: reconciled after ambiguous failure, subscription {SubscriptionId}", again.Id);
                    created = again;
                }

                if (created?.Id == null)
                    throw new SubscriptionFailureException(502, "Billing returned an unreadable response.");
                _logger.LogInformation("Subscribe: created subscription {SubscriptionId} for {Reference}", created.Id, reference);
                return new SubscriptionOutcome(ToDto(created), false);
            }, token);
        }, ct, write: true);

    // ---------------------------------------------------------------- list mine

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string? userName, CancellationToken ct) =>
        Guard<IReadOnlyList<SubscriptionDto>>(async token =>
        {
            var user = await ResolveUserAsync(userName);
            var customerId = await FindCustomerIdAsync(user.Id, token);
            if (customerId == null) return Array.Empty<SubscriptionDto>();
            var subs = await ListCustomerSubscriptionsAsync(customerId.Value, token);
            return subs.Where(InFamily).Select(ToDto).ToList();
        }, ct, write: false);

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionOutcome> SwitchAsync(string? userName, int subscriptionId, string? planHandle, CancellationToken ct) =>
        Guard(async token =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionFailureException(422, "A plan handle is required.");
            var handle = planHandle.Trim();

            var user = await ResolveUserAsync(userName);
            return await _turns.RunAsync(user.Id, async () =>
            {
                var owned = await RequireOwnedAsync(user.Id, subscriptionId, token);
                await RequirePlanAsync(handle, token);

                if (Handle(owned) == handle && IsActive(owned))
                    return new SubscriptionOutcome(ToDto(owned), true);
                if (!IsActive(owned))
                    throw new SubscriptionFailureException(409, "Only an active subscription can be switched.");

                Subscription? moved;
                try
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = handle,
                                    PreservePeriod = true,
                                },
                            },
                        },
                        SendOnce,
                        WriteToken());
                    moved = response.Subscription;
                }
                catch (ApiException<MigrateSubscriptionProductError> ex)
                {
                    throw ex.Error.Match(
                        onErrorListResponseModel: e => new SubscriptionFailureException(422, "Maxio refused the plan change.", e.Errors.ToList(), ex),
                        otherwise: raw => Translate(ex));
                }
                catch (Exception ex) when (IsAmbiguous(ex))
                {
                    moved = await ReadSubscriptionAsync(subscriptionId, token);
                    if (moved == null || Handle(moved) != handle) throw;
                }

                if (moved == null)
                    throw new SubscriptionFailureException(502, "Billing returned an unreadable response.");
                _logger.LogInformation("Switch: subscription {SubscriptionId} now on {Plan}", subscriptionId, handle);
                return new SubscriptionOutcome(ToDto(moved), false);
            }, token);
        }, ct, write: true);

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionOutcome> CancelAsync(string? userName, int subscriptionId, CancellationToken ct) =>
        Guard(async token =>
        {
            var user = await ResolveUserAsync(userName);
            return await _turns.RunAsync(user.Id, async () =>
            {
                var owned = await RequireOwnedAsync(user.Id, subscriptionId, token);
                if (IsEnded(owned))
                    return new SubscriptionOutcome(ToDto(owned), true);

                Subscription? canceled;
                try
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        SendOnce,
                        WriteToken());
                    canceled = response.Subscription;
                }
                catch (ApiException<CancelSubscriptionError> ex)
                {
                    // a 422 may mean "already canceled": reconcile by reading
                    var current = await ReadSubscriptionAsync(subscriptionId, token);
                    if (current != null && IsEnded(current)) return new SubscriptionOutcome(ToDto(current), true);
                    throw Translate(ex);
                }
                catch (Exception ex) when (IsAmbiguous(ex))
                {
                    canceled = await ReadSubscriptionAsync(subscriptionId, token);
                    if (canceled == null || !IsEnded(canceled)) throw;
                }

                if (canceled == null)
                    throw new SubscriptionFailureException(502, "Billing returned an unreadable response.");
                _logger.LogInformation("Cancel: subscription {SubscriptionId} is now {State}", subscriptionId, canceled.State?.Value);
                return new SubscriptionOutcome(ToDto(canceled), false);
            }, token);
        }, ct, write: true);

    // ---------------------------------------------------------------- helpers: customer

    private async Task<ApplicationUser> ResolveUserAsync(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new SubscriptionFailureException(401, "Unauthenticated.");
        var user = await _userManager.FindByNameAsync(userName);
        if (user == null)
            throw new SubscriptionFailureException(401, "Unknown user.");
        return user;
    }

    /// <summary>Returns the Maxio customer id for the reference, or null if there is none. Never creates.</summary>
    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        // anything else (including an unreadable body) is an error, never "absent"
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = user.Id;
        var existing = await FindCustomerIdAsync(reference, ct);
        if (existing != null) return existing.Value;

        var email = user.Email ?? user.UserName ?? reference;
        var local = email.Split('@')[0];
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = local,
                            Email = email,
                            Reference = reference,
                        },
                    },
                },
                SendOnce,
                WriteToken());
            if (response.Customer.Id is int id) return id;
            throw new SubscriptionFailureException(502, "Billing returned an unreadable response.");
        }
        catch (Exception ex) when (ex is ApiException<CreateCustomerError> || IsAmbiguous(ex))
        {
            // it may exist after all (a repeat, a race, or a dropped call): read once more
            var again = await FindCustomerIdAsync(reference, ct);
            if (again != null)
            {
                _logger.LogWarning("EnsureCustomer: reconciled customer for {Reference} after a failed create", reference);
                return again.Value;
            }
            if (ex is ApiException<CreateCustomerError> typed)
                throw Translate(typed);
            throw;
        }
    }

    // ---------------------------------------------------------------- helpers: subscriptions

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s?.Id != null).Select(s => s!).ToList();
    }

    private async Task<List<Subscription>> LiveFamilySubscriptionsAsync(int customerId, CancellationToken ct) =>
        (await ListCustomerSubscriptionsAsync(customerId, ct)).Where(InFamily).Where(s => !IsEnded(s)).ToList();

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct) =>
        (await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;

    /// <summary>Ownership guard: the id must belong to the caller's own Maxio customer, else 404.</summary>
    private async Task<Subscription> RequireOwnedAsync(string reference, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(reference, ct);
        if (customerId != null)
        {
            var owned = (await ListCustomerSubscriptionsAsync(customerId.Value, ct))
                .FirstOrDefault(s => s.Id == subscriptionId && InFamily(s));
            if (owned != null) return owned;
        }
        throw new SubscriptionFailureException(404, "Subscription not found.");
    }

    private bool InFamily(Subscription s) =>
        string.Equals(s.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal);

    private static string? Handle(Subscription s) => s.Product?.Handle;
    private static bool IsActive(Subscription s) => s.State != null && ActiveStates.Contains(s.State.Value);
    private static bool IsEnded(Subscription s) => s.State != null && EndedStates.Contains(s.State.Value);

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.Product?.PriceInCents,
        s.State?.Value,
        IsActive(s),
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CanceledAt);

    // ---------------------------------------------------------------- helpers: plans

    private async Task<(List<Product> Plans, bool Truncated)> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlanPageSize,
                    }, cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw Translate(ex);
            }
            plans.AddRange(items.Select(i => i.Product).Where(p => p?.Handle != null && p.ArchivedAt == null));
            if (items.Count < PlanPageSize) return (plans, false);
        }
        return (plans, true);
    }

    private async Task RequirePlanAsync(string handle, CancellationToken ct)
    {
        var (plans, _) = await LoadPlansAsync(ct);
        if (!plans.Any(p => p.Handle == handle))
            throw new SubscriptionFailureException(422, $"Unknown plan '{handle}'.");
    }

    private static PlanDto ToDto(Product p) =>
        new(p.Handle!, p.Name ?? p.Handle!, p.PriceInCents ?? 0, p.Interval, p.IntervalUnit?.Value);

    // ---------------------------------------------------------------- helpers: errors and budget

    // Writes are not cut by the caller's hang-up: only by the budget.
    private static readonly AsyncLocal<CancellationToken> CurrentWriteToken = new();
    private static CancellationToken WriteToken() => CurrentWriteToken.Value;

    private async Task<T> Guard<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted, bool write)
    {
        using var budget = new CancellationTokenSource(Budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, budget.Token);
        CurrentWriteToken.Value = budget.Token;
        try
        {
            // reads (and the pre-write reads) stop on hang-up too; the write itself runs on the budget alone
            return await work(linked.Token);
        }
        catch (SubscriptionFailureException)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionFailureException(504, "Billing did not answer in time.", inner: ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex, write);
        }
    }

    private static bool IsAmbiguous(Exception ex) => ex is SdkConnectionException;  // includes SdkTimeoutException

    private SubscriptionFailureException Translate(Exception ex, bool write = false)
    {
        switch (ex)
        {
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new SubscriptionFailureException(504, write
                    ? "Billing did not answer in time; the outcome is unknown. Check your subscriptions before retrying."
                    : "Billing did not answer in time.", inner: ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new SubscriptionFailureException(502, write
                    ? "Billing is unreachable; the outcome is unknown. Check your subscriptions before retrying."
                    : "Billing is unreachable.", inner: ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogError(ex, "Maxio answered {Status} on {Method}", status, api.Method);
                // Our credentials or quota are not the caller's fault.
                if (status is 401 or 403) return new SubscriptionFailureException(502, "Billing is unavailable.", inner: ex);
                if (status == 429) return new SubscriptionFailureException(503, "Billing is temporarily unavailable.", inner: ex);
                if (status == 404) return new SubscriptionFailureException(404, "Not found.", inner: ex);
                if (status is 409 or 422) return new SubscriptionFailureException(status, "Billing refused the request.", inner: ex);
                return new SubscriptionFailureException(502, "Billing returned an error.", inner: ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new SubscriptionFailureException(502, "Billing is unavailable.", inner: ex);
            default:
                _logger.LogError(ex, "Unexpected Maxio failure");
                return new SubscriptionFailureException(502, "Billing is unavailable.", inner: ex);
        }
    }
}

/// <summary>Per-key turn-taking on a fixed set of locks: memory does not grow with users.</summary>
public sealed class KeyedTurns
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }
}
