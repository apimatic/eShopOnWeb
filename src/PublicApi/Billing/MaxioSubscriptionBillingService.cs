using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Models = MaxioAdvancedBilling.Models;
using Enums = MaxioAdvancedBilling.Models.Enums;
using CustomerRequests = MaxioAdvancedBilling.Requests.Customers;
using FamilyRequests = MaxioAdvancedBilling.Requests.ProductFamilies;
using StatusRequests = MaxioAdvancedBilling.Requests.SubscriptionStatus;
using SubscriptionRequests = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> over the Maxio Advanced Billing .NET SDK.
/// <list type="bullet">
/// <item>Every inbound request gets one total budget (<see cref="RequestBudget"/>) for all its Maxio calls.
/// Reads also stop when the caller hangs up; writes run on the budget alone.</item>
/// <item>Every write is sent once (<see cref="WriteOnce"/>: no SDK retries). No Maxio write in scope takes an
/// idempotency key, so repeats are answered by a read in front of the write, and a write whose outcome is
/// unknown (timeout, dropped connection, unreadable 2xx) is settled by one read after it.</item>
/// <item>Concurrent copies of the same repeatable request take turns on <see cref="KeyedTurns"/>.</item>
/// </list>
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    internal const int PageSize = 200;   // the SDK's documented per_page maximum for both list operations
    internal const int MaxPages = 5;
    internal static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(15);

    private const string BadProviderResponse = "bad_provider_response";

    /// <summary>Shared by every non-GET call: the SDK never resends a write on its own.</summary>
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly KeyedTurns _turns;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly string _productFamilyId;
    private readonly SemaphoreSlim _siteGate = new(1, 1);
    private volatile Enums.CollectionMethod? _collectionMethod;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        KeyedTurns turns,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _turns = turns;
        _logger = logger;
        // The SDK accepts the family's id or its handle prefixed with "handle:"; handles are stable across re-seeds.
        _productFamilyId = "handle:" + settings.Value.ProductFamilyHandle!.Trim();
    }

    // ------------------------------------------------------------------ public operations

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = new CallBudget(RequestBudget, cancellationToken);
        return await GuardAsync("list plans", budget, cancellationToken, () => FetchPlansAsync(budget.Read));
    }

    public async Task<SubscriptionList> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        using var budget = new CallBudget(RequestBudget, cancellationToken);
        return await GuardAsync("list subscriptions", budget, cancellationToken, async () =>
        {
            var customer = await FindCustomerAsync(subscriber.Reference, budget.Read);
            if (customer is null)
            {
                return new SubscriptionList(Array.Empty<BillingSubscription>(), false);
            }

            var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customer.Id!.Value, budget.Read);
            return new SubscriptionList(subscriptions.Select(ToBilling).ToList(), truncated);
        });
    }

    public async Task<SubscriptionChange> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken)
    {
        using var budget = new CallBudget(RequestBudget, cancellationToken);
        return await GuardAsync("subscribe", budget, cancellationToken, async () =>
        {
            await RequireOfferedPlanAsync(planHandle, budget.Read);

            // One subscriber at a time: a double-click must find what the first click made.
            return await _turns.TakeAsync("subscriber:" + subscriber.Reference, async () =>
            {
                var customerId = await EnsureCustomerAsync(subscriber, budget);

                var existing = await FindLiveSubscriptionAsync(customerId, planHandle, budget.Read, failWhenTruncated: true);
                if (existing is not null)
                {
                    _logger.LogInformation(
                        "Subscribe repeat: Maxio customer {CustomerId} already holds live subscription {SubscriptionId} on plan {PlanHandle}; nothing sent.",
                        customerId, existing.Id, planHandle);
                    return new SubscriptionChange(ToBilling(existing), Changed: false);
                }

                var collectionMethod = await GetInvoiceCollectionMethodAsync(budget.Read);

                var created = await WriteOnceAsync(
                    "subscription",
                    async token =>
                    {
                        try
                        {
                            var response = await _client.Subscriptions.CreateSubscription(
                                new SubscriptionRequests.CreateSubscriptionOperationRequest
                                {
                                    Body = new Models.CreateSubscriptionRequest
                                    {
                                        Subscription = new Models.CreateSubscription
                                        {
                                            ProductHandle = planHandle,
                                            CustomerId = customerId,
                                            // No card is captured in this flow, so the subscription is invoice-collected
                                            // (not charged automatically) with the value the site's architecture accepts.
                                            PaymentCollectionMethod = collectionMethod,
                                        },
                                    },
                                },
                                requestOptions: WriteOnce,
                                cancellationToken: token);
                            return RequireSubscription(response, "create subscription");
                        }
                        catch (ApiException<CreateSubscriptionError> ex)
                        {
                            throw ex.Error.Match(
                                onErrorListResponseModel: body => Rejected("create subscription", ex.StatusCode, body.Errors, ex),
                                otherwise: raw => FromRawError("create subscription", raw, ex));
                        }
                    },
                    token => FindLiveSubscriptionAsync(customerId, planHandle, token, failWhenTruncated: false),
                    budget);

                if (!IsLive(created.State))
                {
                    _logger.LogError(
                        "Maxio created subscription {SubscriptionId} for customer {CustomerId} in state {State}, which is not live.",
                        created.Id, customerId, created.State?.Value);
                    throw new SubscriptionBillingException(HttpStatusCode.BadGateway, "subscription_not_active",
                        $"The billing provider created the subscription in state '{created.State?.Value}', so it is not active.");
                }

                _logger.LogInformation(
                    "Subscribed Maxio customer {CustomerId} to plan {PlanHandle}: subscription {SubscriptionId}, state {State}.",
                    customerId, planHandle, created.Id, created.State?.Value);
                return new SubscriptionChange(ToBilling(created), Changed: true);
            }, budget.Read);
        });
    }

    public async Task<SubscriptionChange> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string planHandle, CancellationToken cancellationToken)
    {
        using var budget = new CallBudget(RequestBudget, cancellationToken);
        return await GuardAsync("switch plan", budget, cancellationToken, async () =>
        {
            await RequireOfferedPlanAsync(planHandle, budget.Read);
            var customerId = await RequireOwnedSubscriptionAsync(subscriber, subscriptionId, budget.Read);

            return await _turns.TakeAsync("subscription:" + subscriptionId, async () =>
            {
                var current = await ReadOwnedSubscriptionAsync(subscriptionId, customerId, budget.Read);
                if (string.Equals(current.Product?.Handle, planHandle, StringComparison.Ordinal))
                {
                    _logger.LogInformation("Switch repeat: subscription {SubscriptionId} is already on plan {PlanHandle}; nothing sent.", subscriptionId, planHandle);
                    return new SubscriptionChange(ToBilling(current), Changed: false);
                }
                if (!IsLive(current.State))
                {
                    throw new SubscriptionBillingException(HttpStatusCode.Conflict, "subscription_not_active",
                        $"Subscription {subscriptionId} is '{current.State?.Value}'; only an active subscription can switch plans.");
                }

                var updated = await WriteOnceAsync(
                    "plan switch",
                    async token =>
                    {
                        try
                        {
                            var response = await _client.Subscriptions.UpdateSubscription(
                                new SubscriptionRequests.UpdateSubscriptionOperationRequest
                                {
                                    SubscriptionId = subscriptionId,
                                    Body = new Models.UpdateSubscriptionRequest
                                    {
                                        Subscription = new Models.UpdateSubscription
                                        {
                                            ProductHandle = planHandle,
                                            // Immediate product change; the new price applies from the next period.
                                            ProductChangeDelayed = false,
                                        },
                                    },
                                },
                                requestOptions: WriteOnce,
                                cancellationToken: token);
                            return RequireSubscription(response, "update subscription");
                        }
                        catch (ApiException<UpdateSubscriptionError> ex)
                        {
                            throw ex.Error.Match(
                                onErrorListResponseModel: body => Rejected("update subscription", ex.StatusCode, body.Errors, ex),
                                otherwise: raw => FromRawError("update subscription", raw, ex));
                        }
                    },
                    async token =>
                    {
                        var after = await ReadOwnedSubscriptionAsync(subscriptionId, customerId, token);
                        return string.Equals(after.Product?.Handle, planHandle, StringComparison.Ordinal) ? after : null;
                    },
                    budget);

                if (!string.Equals(updated.Product?.Handle, planHandle, StringComparison.Ordinal))
                {
                    // The write was accepted; confirm the product from a fresh read before answering.
                    updated = await ReadOwnedSubscriptionAsync(subscriptionId, customerId, budget.Read);
                    if (!string.Equals(updated.Product?.Handle, planHandle, StringComparison.Ordinal))
                    {
                        _logger.LogError("Maxio accepted the switch of subscription {SubscriptionId} to {PlanHandle} but it reads back on {ActualHandle}.",
                            subscriptionId, planHandle, updated.Product?.Handle);
                        throw new SubscriptionBillingException(HttpStatusCode.BadGateway, "switch_not_confirmed",
                            "The billing provider accepted the plan switch but does not show the new plan yet.");
                    }
                }

                _logger.LogInformation("Switched subscription {SubscriptionId} of Maxio customer {CustomerId} from {FromPlan} to {ToPlan}.",
                    subscriptionId, customerId, current.Product?.Handle, planHandle);
                return new SubscriptionChange(ToBilling(updated), Changed: true);
            }, budget.Read);
        });
    }

    public async Task<SubscriptionChange> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken cancellationToken)
    {
        using var budget = new CallBudget(RequestBudget, cancellationToken);
        return await GuardAsync("cancel subscription", budget, cancellationToken, async () =>
        {
            var customerId = await RequireOwnedSubscriptionAsync(subscriber, subscriptionId, budget.Read);

            return await _turns.TakeAsync("subscription:" + subscriptionId, async () =>
            {
                var current = await ReadOwnedSubscriptionAsync(subscriptionId, customerId, budget.Read);
                if (!IsLive(current.State))
                {
                    _logger.LogInformation("Cancel repeat: subscription {SubscriptionId} is already {State}; nothing sent.", subscriptionId, current.State?.Value);
                    return new SubscriptionChange(ToBilling(current), Changed: false);
                }

                var canceled = await WriteOnceAsync(
                    "cancellation",
                    async token =>
                    {
                        try
                        {
                            // No body: no end-of-period or scheduled options, so the cancellation is immediate.
                            var response = await _client.SubscriptionStatus.CancelSubscription(
                                new StatusRequests.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                                requestOptions: WriteOnce,
                                cancellationToken: token);
                            return RequireSubscription(response, "cancel subscription");
                        }
                        catch (ApiException<CancelSubscriptionError> ex)
                        {
                            var failure = ex.Error.Match(
                                onCancelSubscriptionErrorResponse: body => Rejected("cancel subscription", ex.StatusCode, body.Match(
                                    onErrorListResponseModel: list => list.Errors,
                                    onSingleErrorResponseModel: single => new[] { single.Error },
                                    otherwise: _ => Array.Empty<string>()), ex),
                                onNoContent: _ => SubscriptionBillingException.SubscriptionNotFound(subscriptionId),
                                otherwise: raw => FromRawError("cancel subscription", raw, ex));
                            // A 422 is what a racing copy that already canceled it gets: settle it by reading.
                            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                            {
                                throw new ReconcileRequiredException(failure);
                            }
                            throw failure;
                        }
                    },
                    async token =>
                    {
                        var after = await ReadOwnedSubscriptionAsync(subscriptionId, customerId, token);
                        return IsLive(after.State) ? null : after;
                    },
                    budget);

                if (IsLive(canceled.State))
                {
                    canceled = await ReadOwnedSubscriptionAsync(subscriptionId, customerId, budget.Read);
                    if (IsLive(canceled.State))
                    {
                        throw new SubscriptionBillingException(HttpStatusCode.BadGateway, "cancel_not_confirmed",
                            "The billing provider accepted the cancellation but still shows the subscription as active.");
                    }
                }

                _logger.LogInformation("Canceled subscription {SubscriptionId} of Maxio customer {CustomerId}; state {State}.",
                    subscriptionId, customerId, canceled.State?.Value);
                return new SubscriptionChange(ToBilling(canceled), Changed: true);
            }, budget.Read);
        });
    }

    // ------------------------------------------------------------------ catalog

    private async Task<PlanCatalog> FetchPlansAsync(CancellationToken token)
    {
        var (products, truncated) = await ReadAllPagesAsync(async (page, t) =>
        {
            try
            {
                return await _client.ProductFamilies.ListProductsForProductFamily(
                    new FamilyRequests.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = _productFamilyId,
                        Page = page,
                        PerPage = PageSize,
                    },
                    cancellationToken: t);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: _ =>
                    {
                        _logger.LogError("The configured Maxio product family ({ProductFamilyId}) was not found (HTTP {Status}). Check Maxio:ProductFamilyHandle.",
                            _productFamilyId, (int)ex.StatusCode);
                        return new SubscriptionBillingException(HttpStatusCode.BadGateway, "plan_catalog_unavailable",
                            "The subscription plan catalog is not available.", providerStatusCode: ex.StatusCode, innerException: ex);
                    },
                    otherwise: raw => FromRawError("list plans", raw, ex));
            }
        }, token);

        var plans = products
            .Select(p => p.Product)
            .Where(p => !string.IsNullOrWhiteSpace(p.Handle) && p.ArchivedAt is null)
            .Select(p => new Plan(
                p.Id,
                p.Handle!,
                string.IsNullOrWhiteSpace(p.Name) ? p.Handle! : p.Name!,
                p.Description,
                p.PriceInCents,
                p.Interval,
                p.IntervalUnit?.Value))
            .ToList();

        if (truncated)
        {
            _logger.LogWarning("Maxio plan listing hit the cap of {MaxPages} pages x {PageSize}; the result is partial.", MaxPages, PageSize);
        }
        return new PlanCatalog(plans, truncated);
    }

    /// <summary>The plan handle a caller sends must be one this application offers (the configured family's list).</summary>
    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken token)
    {
        var catalog = await FetchPlansAsync(token);
        if (catalog.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
        {
            return;
        }
        throw catalog.Truncated
            ? SubscriptionBillingException.ListTooLarge("plans")
            : SubscriptionBillingException.PlanNotFound(planHandle);
    }

    // ------------------------------------------------------------------ site

    /// <summary>
    /// The invoice-based collection method valid for the configured site: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on legacy statement-based sites. Read once from the site, then cached for
    /// the process lifetime (a site's architecture does not change under a running app); a failed read is not cached.
    /// </summary>
    private async Task<Enums.CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken token)
    {
        if (_collectionMethod is { } cached)
        {
            return cached;
        }

        await _siteGate.WaitAsync(token);
        try
        {
            if (_collectionMethod is null)
            {
                var site = (await _client.Sites.ReadSite(cancellationToken: token)).Site;
                if (site.RelationshipInvoicingEnabled is null)
                {
                    _logger.LogWarning("The Maxio site did not report relationship_invoicing_enabled; assuming Relationship Invoicing (remittance).");
                }
                _collectionMethod = site.RelationshipInvoicingEnabled == false
                    ? Enums.CollectionMethod.Invoice
                    : Enums.CollectionMethod.Remittance;
                _logger.LogInformation("Maxio site architecture read: new subscriptions use payment collection method {CollectionMethod}.", _collectionMethod.Value);
            }
            return _collectionMethod;
        }
        finally
        {
            _siteGate.Release();
        }
    }

    // ------------------------------------------------------------------ customers

    /// <summary>The caller's customer, or null when Maxio has none for the reference. Never creates one.</summary>
    private async Task<Models.Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        Models.CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new CustomerRequests.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var customer = response.Customer;
        if (customer.Id is null || !string.Equals(customer.Reference, reference, StringComparison.Ordinal))
        {
            throw Malformed("The billing provider's customer lookup returned an unexpected customer.");
        }
        return customer;
    }

    /// <summary>Read first; create only when absent. The reference is unique per Maxio site.</summary>
    private async Task<int> EnsureCustomerAsync(Subscriber subscriber, CallBudget budget)
    {
        var existing = await FindCustomerAsync(subscriber.Reference, budget.Read);
        if (existing is not null)
        {
            return existing.Id!.Value;
        }

        var created = await WriteOnceAsync(
            "customer creation",
            async token =>
            {
                try
                {
                    var response = await _client.Customers.CreateCustomer(
                        new CustomerRequests.CreateCustomerOperationRequest
                        {
                            Body = new Models.CreateCustomerRequest
                            {
                                Customer = new Models.CreateCustomer
                                {
                                    FirstName = subscriber.FirstName,
                                    LastName = subscriber.LastName,
                                    Email = subscriber.Email,
                                    Reference = subscriber.Reference,
                                },
                            },
                        },
                        requestOptions: WriteOnce,
                        cancellationToken: token);
                    if (response.Customer.Id is null)
                    {
                        throw Malformed("The billing provider created a customer without an id.");
                    }
                    return response.Customer;
                }
                catch (ApiException<CreateCustomerError> ex)
                {
                    var failure = ex.Error.Match(
                        onCustomerErrorResponseModel: body => Rejected("create customer", ex.StatusCode, CustomerErrors(body), ex),
                        otherwise: raw => FromRawError("create customer", raw, ex));
                    // A 422 may mean the reference was just taken (by a racing request or another instance).
                    if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                    {
                        throw new ReconcileRequiredException(failure);
                    }
                    throw failure;
                }
            },
            token => FindCustomerAsync(subscriber.Reference, token),
            budget);

        _logger.LogInformation("Ensured Maxio customer {CustomerId} for subscriber reference {Reference}.", created.Id, subscriber.Reference);
        return created.Id!.Value;
    }

    private static IReadOnlyList<string> CustomerErrors(Models.CustomerErrorResponseModel body) =>
        body.Errors is null
            ? Array.Empty<string>()
            : body.Errors.Match(
                onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer) ? Array.Empty<string>() : new[] { e.Customer! },
                onListOfString: list => list,
                otherwise: _ => Array.Empty<string>());

    // ------------------------------------------------------------------ subscriptions

    private async Task<(List<Models.Subscription> Items, bool Truncated)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken token)
    {
        var (responses, truncated) = await ReadAllPagesAsync((page, t) =>
            _client.Subscriptions.ListSubscriptions(
                new SubscriptionRequests.ListSubscriptionsRequest
                {
                    CustomerId = customerId,
                    Page = page,
                    PerPage = PageSize,
                },
                cancellationToken: t), token);

        var subscriptions = new List<Models.Subscription>(responses.Count);
        foreach (var response in responses)
        {
            var subscription = response.Subscription ?? throw Malformed("The billing provider returned an empty subscription entry.");
            // Defence in depth: only ever surface or act on subscriptions of this customer.
            if (subscription.Id is not null && subscription.Customer?.Id == customerId)
            {
                subscriptions.Add(subscription);
            }
        }

        if (truncated)
        {
            _logger.LogWarning("Maxio subscription listing for customer {CustomerId} hit the cap of {MaxPages} pages x {PageSize}; the result is partial.",
                customerId, MaxPages, PageSize);
        }
        return (subscriptions, truncated);
    }

    /// <summary>The customer's live subscription on <paramref name="planHandle"/>, if any (the subscribe repeat read).</summary>
    private async Task<Models.Subscription?> FindLiveSubscriptionAsync(int customerId, string planHandle, CancellationToken token, bool failWhenTruncated)
    {
        var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customerId, token);
        var match = subscriptions
            .Where(s => IsLive(s.State) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();
        if (match is null && truncated && failWhenTruncated)
        {
            // Fail closed: an unread page might hold the live subscription, and creating another would duplicate it.
            throw SubscriptionBillingException.ListTooLarge("subscriptions");
        }
        return match;
    }

    /// <summary>The subscription id a caller sends must be one of the caller's own. Returns the caller's customer id.</summary>
    private async Task<int> RequireOwnedSubscriptionAsync(Subscriber subscriber, int subscriptionId, CancellationToken token)
    {
        var customer = await FindCustomerAsync(subscriber.Reference, token)
            ?? throw SubscriptionBillingException.SubscriptionNotFound(subscriptionId);
        var customerId = customer.Id!.Value;

        var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customerId, token);
        if (subscriptions.Any(s => s.Id == subscriptionId))
        {
            return customerId;
        }
        throw truncated
            ? SubscriptionBillingException.ListTooLarge("subscriptions")
            : SubscriptionBillingException.SubscriptionNotFound(subscriptionId);
    }

    private async Task<Models.Subscription> ReadOwnedSubscriptionAsync(int subscriptionId, int customerId, CancellationToken token)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new SubscriptionRequests.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: token);
        var subscription = RequireSubscription(response, "read subscription");
        if (subscription.Customer?.Id is { } owner && owner != customerId)
        {
            throw SubscriptionBillingException.SubscriptionNotFound(subscriptionId);
        }
        return subscription;
    }

    private static Models.Subscription RequireSubscription(Models.SubscriptionResponse response, string operation) =>
        response.Subscription is { Id: not null } subscription
            ? subscription
            : throw Malformed($"The billing provider's {operation} answer carried no subscription.");

    /// <summary>Ended states; everything else (including a state this SDK does not know) counts as live.</summary>
    internal static bool IsLive(Enums.SubscriptionState? state) =>
        state is null ||
        !(state == Enums.SubscriptionState.Canceled ||
          state == Enums.SubscriptionState.Expired ||
          state == Enums.SubscriptionState.FailedToCreate ||
          state == Enums.SubscriptionState.TrialEnded);

    private static BillingSubscription ToBilling(Models.Subscription s)
    {
        var live = IsLive(s.State);
        return new BillingSubscription(
            Id: s.Id!.Value,
            State: s.State?.Value ?? "unknown",
            IsLive: live,
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            PlanPriceInCents: s.Product?.PriceInCents,
            BilledPriceInCents: s.ProductPriceInCents,
            Currency: s.Currency,
            NextBillingAt: live ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            CurrentPeriodEndsAt: s.CurrentPeriodEndsAt,
            CanceledAt: s.CanceledAt,
            CreatedAt: s.CreatedAt);
    }

    // ------------------------------------------------------------------ paging

    /// <summary>
    /// Walks page/per_page pages until a short page, under a hard page cap. Truncated = the cap was hit, so the
    /// caller must treat the result as partial.
    /// </summary>
    private static async Task<(List<T> Items, bool Truncated)> ReadAllPagesAsync<T>(
        Func<int, CancellationToken, Task<IReadOnlyList<T>>> fetchPage, CancellationToken token)
    {
        var items = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await fetchPage(page, token);
            items.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return (items, false);
            }
        }
        return (items, true);
    }

    // ------------------------------------------------------------------ writes

    /// <summary>
    /// Sends a write once. When its outcome is unknown (timeout, dropped connection, budget expiry, an unreadable
    /// 2xx) or a refusal may mean "already done" (<see cref="ReconcileRequiredException"/>), runs
    /// <paramref name="reconcile"/> once on a fresh short budget: a match is the success; no match keeps the error
    /// (an unknown outcome becomes a 504, never a success). Every other provider answer stands.
    /// </summary>
    private async Task<T> WriteOnceAsync<T>(
        string action,
        Func<CancellationToken, Task<T>> send,
        Func<CancellationToken, Task<T?>> reconcile,
        CallBudget budget)
        where T : class
    {
        Exception ambiguous;
        try
        {
            return await send(budget.Write);
        }
        catch (SdkConnectionException ex)                // includes SdkTimeoutException
        {
            ambiguous = ex;
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            ambiguous = ex;
        }
        catch (SubscriptionBillingException ex) when (ex.Code == BadProviderResponse)
        {
            ambiguous = ex;
        }
        catch (OperationCanceledException ex) when (budget.Expired)
        {
            ambiguous = ex;
        }
        catch (ReconcileRequiredException ex)
        {
            ambiguous = ex;
        }

        _logger.LogWarning(ambiguous is ReconcileRequiredException ? null : ambiguous,
            "Maxio {Action} outcome is not settled ({Reason}); reading back once to reconcile.",
            action, ambiguous is ReconcileRequiredException r ? $"provider refused with {(int?)r.Failure.ProviderStatusCode}" : ambiguous.GetType().Name);

        T? found = null;
        using (var reconcileBudget = new CancellationTokenSource(ReconcileBudget))
        {
            try
            {
                found = await reconcile(reconcileBudget.Token);
            }
            catch (Exception ex) when (ex is SdkException or OperationCanceledException or SubscriptionBillingException)
            {
                _logger.LogWarning(ex, "Maxio {Action} reconciliation read failed.", action);
            }
        }

        if (found is not null)
        {
            _logger.LogInformation("Maxio {Action} reconciled: the read-back shows it took effect.", action);
            return found;
        }

        if (ambiguous is ReconcileRequiredException refusal)
        {
            throw refusal.Failure;
        }

        _logger.LogError(ambiguous, "Maxio {Action} outcome is unknown: the write may or may not have taken effect.", action);
        throw SubscriptionBillingException.OutcomeUnknown(action, ambiguous);
    }

    // ------------------------------------------------------------------ error boundary

    private async Task<T> GuardAsync<T>(string operation, CallBudget budget, CancellationToken callerToken, Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
        catch (OperationCanceledException ex) when (budget.Expired && !callerToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Operation} exceeded the {Budget}s request budget.", operation, RequestBudget.TotalSeconds);
            throw new SubscriptionBillingException(HttpStatusCode.GatewayTimeout, "billing_timeout",
                "The billing provider did not respond in time.", innerException: ex);
        }
    }

    /// <summary>One mapping from SDK failure kind to caller-facing outcome, shared by every call site.</summary>
    private SubscriptionBillingException Translate(string operation, SdkException exception)
    {
        switch (exception)
        {
            case ApiException<RawError> raw:
                return FromRawError(operation, raw.Error, raw);
            case ResponseDeserializationException unreadable:
                if ((int)unreadable.StatusCode is >= 200 and < 300)
                {
                    _logger.LogError(unreadable, "Maxio {Operation} returned a success body that could not be read.", operation);
                    return new SubscriptionBillingException(HttpStatusCode.BadGateway, BadProviderResponse,
                        "The billing provider returned a response that could not be processed.",
                        providerStatusCode: unreadable.StatusCode, innerException: unreadable);
                }
                return FromStatus(operation, unreadable.StatusCode, Array.Empty<string>(), unreadable);
            case ApiException api:
                return FromStatus(operation, api.StatusCode, Array.Empty<string>(), api);
            case SdkTimeoutException timeout:
                _logger.LogError(timeout, "Maxio {Operation} timed out after {Timeout}.", operation, timeout.Timeout);
                return new SubscriptionBillingException(HttpStatusCode.GatewayTimeout, "billing_timeout",
                    "The billing provider did not respond in time.", innerException: timeout);
            case SdkConnectionException connection:
                _logger.LogError(connection, "Maxio {Operation} could not reach the provider.", operation);
                return new SubscriptionBillingException(HttpStatusCode.BadGateway, "billing_unreachable",
                    "The billing provider could not be reached.", innerException: connection);
            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio {Operation} has no usable credentials. Check Maxio:ApiKey.", operation);
                return new SubscriptionBillingException(HttpStatusCode.InternalServerError, "billing_misconfigured",
                    "Subscription billing is not configured correctly.", innerException: auth);
            default:
                _logger.LogError(exception, "Maxio {Operation} failed.", operation);
                return new SubscriptionBillingException(HttpStatusCode.BadGateway, "billing_error",
                    "The billing provider request failed.", innerException: exception);
        }
    }

    private SubscriptionBillingException FromRawError(string operation, RawError raw, ApiException exception) =>
        FromStatus(operation, raw.StatusCode, ParseErrorStrings(SafeRead(raw)), exception);

    private SubscriptionBillingException Rejected(string operation, HttpStatusCode status, IReadOnlyList<string> errors, ApiException exception) =>
        FromStatus(operation, status, errors.Where(e => !string.IsNullOrWhiteSpace(e)).Take(10).ToList(), exception);

    private SubscriptionBillingException FromStatus(string operation, HttpStatusCode status, IReadOnlyList<string> details, Exception exception)
    {
        var code = (int)status;
        if (code is 401 or 403)
        {
            // Our credentials, not the caller's: never tell the caller they are unauthorized.
            _logger.LogError("Maxio rejected our credentials on {Operation} (HTTP {Status}). Check Maxio:ApiKey and Maxio:Subdomain/BaseUrl.", operation, code);
            return new SubscriptionBillingException(HttpStatusCode.BadGateway, "billing_unavailable",
                "Subscription billing is temporarily unavailable.", providerStatusCode: status, innerException: exception);
        }
        if (code == 429)
        {
            _logger.LogWarning("Maxio rate-limited {Operation}: {Details}", operation, string.Join(" | ", details));
            return new SubscriptionBillingException(HttpStatusCode.ServiceUnavailable, "billing_busy",
                "Subscription billing is busy; try again shortly.", providerStatusCode: status, innerException: exception);
        }
        if (code is >= 400 and < 500)
        {
            _logger.LogWarning("Maxio refused {Operation} with HTTP {Status}: {Details}", operation, code, string.Join(" | ", details));
            return new SubscriptionBillingException(status, "billing_rejected",
                "The billing provider rejected the request.", details, status, exception);
        }
        _logger.LogError("Maxio {Operation} failed with HTTP {Status}: {Details}", operation, code, string.Join(" | ", details));
        return new SubscriptionBillingException(HttpStatusCode.BadGateway, "billing_unavailable",
            "The billing provider failed to process the request.", providerStatusCode: status, innerException: exception);
    }

    private static string SafeRead(RawError raw)
    {
        try
        {
            return raw.ReadAsString();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>Pulls Maxio's error strings (<c>errors: [...]</c> or <c>error: "..."</c>) out of a raw body, if it is JSON.</summary>
    internal static IReadOnlyList<string> ParseErrorStrings(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Array.Empty<string>();
            }
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            {
                return errors.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => Truncate(e.GetString()!))
                    .Take(10)
                    .ToList();
            }
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            {
                return new[] { Truncate(error.GetString()!) };
            }
        }
        catch (JsonException)
        {
            // Not JSON (a gateway or proxy page): no caller-safe detail to carry.
        }
        return Array.Empty<string>();
    }

    private static string Truncate(string value) => value.Length <= 500 ? value : value[..500];

    private static SubscriptionBillingException Malformed(string message) =>
        new(HttpStatusCode.BadGateway, BadProviderResponse, message);

    /// <summary>A provider refusal that may mean the write already took effect; settled by a read.</summary>
    private sealed class ReconcileRequiredException : Exception
    {
        public ReconcileRequiredException(SubscriptionBillingException failure) : base(failure.Message, failure)
        {
            Failure = failure;
        }

        public SubscriptionBillingException Failure { get; }
    }

    /// <summary>One total budget per inbound request. Reads also honour the caller's abort; writes do not.</summary>
    private sealed class CallBudget : IDisposable
    {
        private readonly CancellationTokenSource _budget;
        private readonly CancellationTokenSource _read;

        public CallBudget(TimeSpan budget, CancellationToken callerToken)
        {
            _budget = new CancellationTokenSource(budget);
            _read = CancellationTokenSource.CreateLinkedTokenSource(_budget.Token, callerToken);
        }

        public CancellationToken Read => _read.Token;
        public CancellationToken Write => _budget.Token;
        public bool Expired => _budget.IsCancellationRequested;

        public void Dispose()
        {
            _read.Dispose();
            _budget.Dispose();
        }
    }
}
