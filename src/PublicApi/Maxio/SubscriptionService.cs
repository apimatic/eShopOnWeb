using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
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
/// Subscription capability over Maxio Advanced Billing (system of record).
/// Every failure leaves this class as a <see cref="SubscriptionException"/> (or the caller's own cancellation).
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    // Total budget of one service call (a subscribe makes up to ~5 sequential Maxio calls).
    internal static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private const int PlanPageSize = 200;
    private const int PlanPageCap = 10;

    // Writes are never resent by the SDK: reconciliation owns the outcome.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly InFlight _inFlight;
    private readonly ISubscriberContacts _contacts;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, InFlight inFlight, ISubscriberContacts contacts,
        IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _inFlight = inFlight;
        _contacts = contacts;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListing> ListPlansAsync(CancellationToken requestAborted) =>
        Bounded("list-plans", requestAborted, ct => ReadPlansAsync(ct));

    private async Task<PlanListing> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanView>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                },
                cancellationToken: ct);

            foreach (var item in products)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null) continue;
                plans.Add(new PlanView(p.Handle, p.Name ?? p.Handle, p.PriceInCents ?? 0, p.Interval,
                    p.IntervalUnit?.ToString(), p.RequireCreditCard ?? false));
            }

            if (products.Count < PlanPageSize) break;
            if (page >= PlanPageCap) { truncated = true; break; }
        }

        if (truncated) _logger.LogWarning("Plan listing truncated at {Pages} pages", PlanPageCap);
        return new PlanListing(plans, truncated);
    }

    private async Task<PlanView> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(422, "A plan handle is required.");
        var listing = await ReadPlansAsync(ct);
        var plan = listing.Plans.FirstOrDefault(p => p.Handle == handle);
        if (plan is not null) return plan;
        if (listing.Truncated)
            throw new SubscriptionException(503, "The plan catalog is temporarily too large to validate; try again later.");
        throw new SubscriptionException(422, "Unknown plan handle.");
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionView> SubscribeAsync(string userName, string planHandle) =>
        Bounded("subscribe", null, async ct =>
        {
            var plan = await RequirePlanAsync(planHandle, ct);
            if (plan.RequiresPaymentMethod)
                throw new SubscriptionException(422, "This plan requires a payment method, which this API does not capture.");

            return await _inFlight.Share($"sub:{userName}:{plan.Handle}", async () =>
            {
                var customerId = await ResolveCustomerAsync(userName, ct);

                var held = await FindLiveAsync(customerId, plan.Handle, ct);
                if (held is not null) return held;

                try
                {
                    var created = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    // invoice-based collection: no card capture / 3-DS is needed
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        }, NoRetry, ct);
                    var sub = created.Subscription
                        ?? throw new SubscriptionException(502, "Billing returned an unreadable subscription.");
                    _logger.LogInformation("Subscribed customer {CustomerId} to {Plan} (subscription {SubscriptionId})",
                        customerId, plan.Handle, sub.Id);
                    return ToView(sub);
                }
                catch (Exception ex) when (IsUnknownOutcome(ex))
                {
                    _logger.LogWarning("Subscribe outcome unknown ({Kind}); reconciling", ex.GetType().Name);
                    held = await FindLiveAsync(customerId, plan.Handle, CancellationToken.None);
                    if (held is not null) return held;
                    throw;
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    throw new SubscriptionException(422, Rejection(ex, "Billing rejected the subscription."), ex);
                }
            });
        });

    private async Task<int> ResolveCustomerAsync(string userName, CancellationToken ct) =>
        await _inFlight.Share($"cust:{userName}", async () =>
        {
            var found = await FindCustomerIdAsync(userName, ct);
            if (found is int id) return id;

            var email = await _contacts.GetEmailAsync(userName, ct);
            if (string.IsNullOrWhiteSpace(email))
                throw new SubscriptionException(422, "The account has no e-mail address to bill.");
            var at = email.IndexOf('@');
            var first = at > 0 ? email[..at] : email;
            var last = at > 0 && at < email.Length - 1 ? email[(at + 1)..] : "customer";

            try
            {
                var created = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = last,
                                Email = email,
                                Reference = userName,
                            },
                        },
                    }, NoRetry, ct);
                if (created.Customer.Id is int newId) return newId;
                throw new SubscriptionException(502, "Billing returned an unreadable customer.");
            }
            catch (Exception ex) when (IsUnknownOutcome(ex) || ex is ApiException)
            {
                // unknown outcome / already-exists refusal: read again, answer with what Maxio holds
                _logger.LogWarning("Customer create did not confirm ({Kind}); re-reading", ex.GetType().Name);
                var again = await FindCustomerIdAsync(userName, CancellationToken.None);
                if (again is int id2) return id2;
                throw;
            }
        });

    private async Task<int?> FindCustomerIdAsync(string userName, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(s => s.Subscription).OfType<Subscription>().ToList();
    }

    private async Task<SubscriptionView?> FindLiveAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await ListSubscriptionsAsync(customerId, ct);
        var match = subs.FirstOrDefault(s => s.Product?.Handle == planHandle && IsLive(s.State));
        return match is null ? null : ToView(match);
    }

    // ---------------------------------------------------------------- list

    public Task<IReadOnlyList<SubscriptionView>> ListMineAsync(string userName, CancellationToken requestAborted) =>
        Bounded<IReadOnlyList<SubscriptionView>>("list-mine", requestAborted, async ct =>
        {
            var customerId = await FindCustomerIdAsync(userName, ct);
            if (customerId is null) return Array.Empty<SubscriptionView>();
            var subs = await ListSubscriptionsAsync(customerId.Value, ct);
            return subs.Select(ToView).ToList();
        });

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionView> SwitchAsync(string userName, int subscriptionId, string planHandle) =>
        Bounded("switch", null, async ct =>
        {
            var plan = await RequirePlanAsync(planHandle, ct);
            return await _inFlight.Share($"sw:{userName}:{subscriptionId}:{plan.Handle}", async () =>
            {
                var current = await OwnedSubscriptionAsync(userName, subscriptionId, ct);
                if (IsLive(current.State) && current.Product?.Handle == plan.Handle) return ToView(current);
                if (!(Is(current.State, SubscriptionState.Active) || Is(current.State, SubscriptionState.Trialing)))
                    throw new SubscriptionException(409, "The subscription is not in a state that can change plan.");

                try
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                            },
                        }, NoRetry, ct);
                    var sub = migrated.Subscription
                        ?? throw new SubscriptionException(502, "Billing returned an unreadable subscription.");
                    _logger.LogInformation("Subscription {SubscriptionId} moved to {Plan}", subscriptionId, plan.Handle);
                    return ToView(sub);
                }
                catch (Exception ex) when (IsUnknownOutcome(ex))
                {
                    _logger.LogWarning("Switch outcome unknown ({Kind}); reconciling", ex.GetType().Name);
                    var now = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                    if (now.Product?.Handle == plan.Handle) return ToView(now);
                    throw;
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    throw new SubscriptionException(422, Rejection(ex, "Billing rejected the plan change."), ex);
                }
            });
        });

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionView> CancelAsync(string userName, int subscriptionId) =>
        Bounded("cancel", null, ct =>
            _inFlight.Share($"can:{userName}:{subscriptionId}", async () =>
            {
                var current = await OwnedSubscriptionAsync(userName, subscriptionId, ct);
                if (Is(current.State, SubscriptionState.Canceled)) return ToView(current);

                try
                {
                    var canceled = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, ct);
                    var sub = canceled.Subscription
                        ?? throw new SubscriptionException(502, "Billing returned an unreadable subscription.");
                    _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
                    return ToView(sub);
                }
                catch (Exception ex) when (IsUnknownOutcome(ex) || (ex is ApiException api && api.StatusCode == HttpStatusCode.UnprocessableEntity))
                {
                    _logger.LogWarning("Cancel did not confirm ({Kind}); reconciling", ex.GetType().Name);
                    var now = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                    if (Is(now.State, SubscriptionState.Canceled)) return ToView(now);
                    if (ex is ApiException) throw new SubscriptionException(409, "Billing refused to cancel this subscription.", ex);
                    throw;
                }
            }));

    // ---------------------------------------------------------------- helpers

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            return r.Subscription ?? throw new SubscriptionException(502, "Billing returned an unreadable subscription.");
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SubscriptionException(404, "Subscription not found.", ex);
        }
    }

    /// <summary>The subscription, only if it belongs to the caller's Maxio customer; otherwise 404 (no write follows).</summary>
    private async Task<Subscription> OwnedSubscriptionAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(userName, ct);
        if (customerId is null) throw new SubscriptionException(404, "Subscription not found.");
        var sub = await ReadSubscriptionAsync(subscriptionId, ct);
        if (sub.Customer?.Id != customerId) throw new SubscriptionException(404, "Subscription not found.");
        return sub;
    }

    private static bool Is(SubscriptionState? state, SubscriptionState expected) => state is not null && state == expected;

    private bool IsLive(SubscriptionState? state)
    {
        if (state is null) return false;
        if (!SubscriptionState.TryGetKnownValue(state.Value, out _))
        {
            _logger.LogWarning("Unknown subscription state {State}", state.Value);
            return false;
        }
        return !(state == SubscriptionState.Canceled || state == SubscriptionState.Expired
                 || state == SubscriptionState.FailedToCreate || state == SubscriptionState.TrialEnded);
    }

    private static SubscriptionView ToView(Subscription s) => new(
        s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.State?.ToString(),
        s.NextAssessmentAt, s.CanceledAt);

    private static bool IsUnknownOutcome(Exception ex) => ex is SdkConnectionException;

    private static string Rejection(ApiException ex, string fallback)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> c when c.Error.TryGetErrorListResponseModel(out var a): errors = a.Errors; break;
            case ApiException<MigrateSubscriptionProductError> m when m.Error.TryGetErrorListResponseModel(out var b): errors = b.Errors; break;
        }
        return errors is { Count: > 0 } ? string.Join(" ", errors) : fallback;
    }

    /// <summary>One budget for the whole call; every failure becomes a <see cref="SubscriptionException"/>.</summary>
    private async Task<T> Bounded<T>(string operation, CancellationToken? requestAborted, Func<CancellationToken, Task<T>> call)
    {
        // reads link the request's abort token; writes run on the budget alone
        using var cts = requestAborted is { } abort
            ? CancellationTokenSource.CreateLinkedTokenSource(abort)
            : new CancellationTokenSource();
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (requestAborted is { IsCancellationRequested: true }) { throw; }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionException(504, "Billing did not answer in time.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("{Operation}: Maxio timed out", operation);
            throw new SubscriptionException(504, "Billing did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("{Operation}: Maxio unreachable", operation);
            throw new SubscriptionException(502, "Billing is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("{Operation}: Maxio credentials missing or rejected", operation);
            throw new SubscriptionException(502, "Billing is unavailable.", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError("{Operation}: Maxio answered {Status} ({Kind})", operation, status, ex.GetType().Name);
            // our credentials/quota are not the caller's fault
            throw status switch
            {
                401 or 403 => new SubscriptionException(502, "Billing is unavailable.", ex),
                429 => new SubscriptionException(503, "Billing is busy; try again shortly.", ex),
                _ => new SubscriptionException(502, "Billing returned an unexpected response.", ex),
            };
        }
    }
}
