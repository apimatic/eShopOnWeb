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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using E = MaxioAdvancedBilling.Models.Enums;
using M = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing.
/// <list type="bullet">
/// <item>Every write is sent exactly once (<see cref="SendOnce"/>); reads keep the client's retries.</item>
/// <item>Repeatable writes (ensure customer, subscribe, switch, cancel) read first and answer a repeat with
/// what already exists; after a dropped connection or timeout they read again instead of resending.</item>
/// <item>Each public operation runs on one total budget (<see cref="OperationBudget"/>); reads also stop when
/// the caller goes away, writes never do (they may already have landed).</item>
/// </list>
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Total time one public operation may take, all Maxio calls included.</summary>
    public static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(30);

    /// <summary>Budget of the read that settles a write whose outcome is unknown.</summary>
    public static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(10);

    public const int PlansPerPage = 200;   // the listing's documented maximum
    public const int MaxPlanPages = 10;    // backstop: never walk more than 2,000 products
    private static readonly TimeSpan PlanCacheTtl = TimeSpan.FromMinutes(2);

    private const string CancellationMessage = "Canceled by the shopper from eShopOnWeb.";

    /// <summary>Retries off: a write goes out once. Shared by every non-GET call.</summary>
    internal static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IMemoryCache _cache;
    private readonly KeyedTurns _turns;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly string _productFamilyHandle;
    private readonly string _planCacheKey;
    private volatile E.CollectionMethod? _collectionMethod;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        IMemoryCache cache,
        KeyedTurns turns,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _cache = cache;
        _turns = turns;
        _logger = logger;
        _productFamilyHandle = settings.Value.ProductFamilyHandle!.Trim();
        _planCacheKey = $"maxio:plans:{_productFamilyHandle}";
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        RunAsync("list-plans", scope => GetCatalogAsync(allowCached: true, scope.Read), cancellationToken);

    /// <summary>
    /// The plan handle a caller sends must be one the configured family listing returns (cross-operation
    /// invariant for CreateSubscription and MigrateSubscriptionProduct).
    /// </summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailure.InvalidRequest, "A plan handle is required.");
        }

        var handle = planHandle.Trim();
        var catalog = await GetCatalogAsync(allowCached: true, ct);
        var plan = Find(catalog, handle);
        if (plan is null)
        {
            // The cached listing may predate a newly added plan: look once more at the live listing.
            catalog = await GetCatalogAsync(allowCached: false, ct);
            plan = Find(catalog, handle);
        }

        if (plan is not null)
        {
            return plan;
        }

        if (!catalog.IsComplete)
        {
            throw new BillingException(BillingFailure.ProviderUnavailable,
                "The plan catalog could not be read completely, so the plan could not be verified. Please try again later.");
        }

        throw new BillingException(BillingFailure.InvalidRequest,
            $"'{handle}' is not an available plan. Use GET /api/subscription-plans to list the plans on offer.");

        static SubscriptionPlan? Find(PlanCatalog c, string h) =>
            c.Plans.FirstOrDefault(p => SameHandle(p.Handle, h));
    }

    private async Task<PlanCatalog> GetCatalogAsync(bool allowCached, CancellationToken ct)
    {
        if (allowCached && _cache.TryGetValue(_planCacheKey, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var catalog = await FetchCatalogAsync(ct);
        if (catalog.IsComplete)
        {
            _cache.Set(_planCacheKey, catalog, PlanCacheTtl);
        }

        return catalog;
    }

    private async Task<PlanCatalog> FetchCatalogAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var seenProductIds = new HashSet<int>();
        var complete = false;

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<M.ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _productFamilyHandle,
                        Page = page,
                        PerPage = PlansPerPage,
                    },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogError("Maxio product family configured as Maxio:ProductFamilyHandle was not found (HTTP 404).");
                throw new BillingException(BillingFailure.ProviderError, "The plan catalog is not available: the configured product family was not found.");
            }
            catch (SdkException ex)
            {
                throw Translate("list-plans", ex);
            }

            var progressed = false;
            foreach (var product in items.Select(i => i?.Product))
            {
                if (product?.Id is { } id && !seenProductIds.Add(id))
                {
                    continue;   // a page repeating products already seen: the provider is not advancing
                }

                progressed = true;
                if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(ToPlan(product));
            }

            if (items.Count < PlansPerPage)
            {
                complete = true;
                break;
            }

            if (!progressed)
            {
                _logger.LogWarning("Maxio plan listing stopped advancing at page {Page}; the plan list is partial.", page);
                break;
            }
        }

        if (!complete)
        {
            _logger.LogWarning("Maxio plan listing was cut short ({MaxPages} pages of {PerPage}); returning a partial plan list.", MaxPlanPages, PlansPerPage);
        }

        return new PlanCatalog(plans, complete);
    }

    // ---------------------------------------------------------------- my subscriptions

    public Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken) =>
        RunAsync<IReadOnlyList<SubscriptionSummary>>("list-subscriptions", async scope =>
        {
            // A read never creates a customer: a shopper Maxio does not know yet simply has no subscriptions.
            var maxioCustomer = await FindCustomerAsync(customer.Reference, scope.Read);
            if (maxioCustomer is null)
            {
                return Array.Empty<SubscriptionSummary>();
            }

            var subscriptions = await ListSubscriptionsAsync(maxioCustomer.Id!.Value, scope.Read);
            return subscriptions
                .OrderByDescending(s => s.CreatedAt)
                .Select(ToSummary)
                .ToList();
        }, cancellationToken);

    // ---------------------------------------------------------------- subscribe

    public Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken) =>
        RunAsync("subscribe", async scope =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, scope.Read);

            return await _turns.TakeAsync(LockKey(customer), async () =>
            {
                var maxioCustomer = await EnsureCustomerAsync(customer, scope);
                var customerId = maxioCustomer.Id!.Value;

                // A repeat (double-click, client retry): a live subscription to this plan is the answer.
                var existing = FindLiveOnPlan(await ListSubscriptionsAsync(customerId, scope.Read), plan.Handle);
                if (existing is not null)
                {
                    _logger.LogInformation("Subscribe repeat for customer {Reference}: subscription {SubscriptionId} already on plan {Plan}.",
                        customer.Reference, existing.Id, plan.Handle);
                    return new SubscribeResult(ToSummary(existing), Created: false);
                }

                var collectionMethod = await ResolveCollectionMethodAsync(scope.Read);
                var created = await CreateSubscriptionOnceAsync(customer, customerId, plan.Handle, collectionMethod, scope);
                return new SubscribeResult(ToSummary(created), Created: true);
            }, scope.Read);
        }, cancellationToken);

    /// <summary>
    /// Shoppers subscribe without a card, so collection is never automatic: Maxio invoices them instead.
    /// The valid non-automatic method depends on the site's architecture — <c>remittance</c> with Relationship
    /// Invoicing, <c>invoice</c> on legacy statement-based sites. Read once per process (it does not change at
    /// runtime); a failed read is not cached.
    /// </summary>
    private async Task<E.CollectionMethod> ResolveCollectionMethodAsync(CancellationToken ct)
    {
        if (_collectionMethod is { } known)
        {
            return known;
        }

        M.SiteResponse response;
        try
        {
            response = await _client.Sites.ReadSite(cancellationToken: ct);
        }
        catch (SdkException ex)
        {
            throw Translate("read-site", ex);
        }

        // A null flag is treated as the current (Relationship Invoicing) architecture.
        var method = response.Site.RelationshipInvoicingEnabled == false
            ? E.CollectionMethod.Invoice
            : E.CollectionMethod.Remittance;
        _logger.LogInformation("Maxio site uses {Architecture}; subscriptions are created with '{CollectionMethod}' collection.",
            method == E.CollectionMethod.Invoice ? "statement-based invoicing" : "Relationship Invoicing", method);
        _collectionMethod = method;
        return method;
    }

    private async Task<M.Subscription> CreateSubscriptionOnceAsync(
        BillingCustomer customer, int customerId, string planHandle, E.CollectionMethod collectionMethod, OperationScope scope)
    {
        const string op = "create-subscription";
        Task<M.Subscription?> Confirm(CancellationToken ct) => FindLiveOnPlanAsync(customerId, planHandle, ct);

        M.SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new M.CreateSubscriptionRequest
                    {
                        Subscription = new M.CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: scope.Write);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var errors = ex.Error.Match<IReadOnlyList<string>>(
                onErrorListResponseModel: m => m.Errors,
                otherwise: ReadRawErrors);
            throw ex.StatusCode == HttpStatusCode.UnprocessableEntity ? Refused(op, errors) : Translate(op, ex);
        }
        catch (Exception ex) when (IsAmbiguous(ex, scope))
        {
            return await SettleAmbiguousWriteAsync(op, ex, Confirm);
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }

        var subscription = response.Subscription;
        if (subscription is null || subscription.Id is null)
        {
            // 2xx without a readable subscription: find out from Maxio what this write produced.
            return await SettleAmbiguousWriteAsync(op, null, Confirm);
        }

        if (subscription.State == E.SubscriptionState.FailedToCreate)
        {
            _logger.LogWarning("Maxio created subscription {SubscriptionId} in state failed_to_create.", subscription.Id);
            throw new BillingException(BillingFailure.Rejected, "The billing provider could not activate the subscription.");
        }

        _logger.LogInformation("Created Maxio subscription {SubscriptionId} on plan {Plan} for customer {Reference} (state {State}).",
            subscription.Id, planHandle, customer.Reference, subscription.State);
        return subscription;
    }

    // ---------------------------------------------------------------- switch plan

    public Task<SubscriptionSummary> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string planHandle, CancellationToken cancellationToken) =>
        RunAsync("switch-plan", async scope =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, scope.Read);

            return await _turns.TakeAsync(LockKey(customer), async () =>
            {
                var owned = await RequireOwnedSubscriptionAsync(customer, subscriptionId, scope.Read);

                if (SameHandle(owned.Product?.Handle, plan.Handle))
                {
                    return ToSummary(owned);   // already on the requested plan: a repeat
                }

                if (!(owned.State == E.SubscriptionState.Active || owned.State == E.SubscriptionState.Trialing))
                {
                    throw new BillingException(BillingFailure.Conflict,
                        $"Only active or trialing subscriptions can change plans; this subscription is '{owned.State}'.");
                }

                var migrated = await MigrateOnceAsync(customer, subscriptionId, plan.Handle, scope);
                return ToSummary(migrated);
            }, scope.Read);
        }, cancellationToken);

    private async Task<M.Subscription> MigrateOnceAsync(BillingCustomer customer, int subscriptionId, string planHandle, OperationScope scope)
    {
        const string op = "migrate-subscription";
        Task<M.Subscription?> Confirm(CancellationToken ct) =>
            ReadSubscriptionWhereAsync(subscriptionId, s => SameHandle(s.Product?.Handle, planHandle), ct);

        M.SubscriptionResponse response;
        try
        {
            response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new M.SubscriptionProductMigrationRequest
                    {
                        Migration = new M.SubscriptionProductMigration
                        {
                            ProductHandle = planHandle,
                            // Keep the billing period and prorate: a downgrade leaves a credit, not a balance.
                            PreservePeriod = true,
                        },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: scope.Write);
        }
        catch (ApiException<MigrateSubscriptionProductError> ex)
        {
            var errors = ex.Error.Match<IReadOnlyList<string>>(
                onErrorListResponseModel: m => m.Errors,
                otherwise: ReadRawErrors);
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // A 422 may mean "already on this product": the subscription in the target state is the answer.
                var already = await ConfirmAsync(op, Confirm);
                if (already is not null)
                {
                    return already;
                }

                throw Refused(op, errors);
            }

            throw Translate(op, ex);
        }
        catch (Exception ex) when (IsAmbiguous(ex, scope))
        {
            return await SettleAmbiguousWriteAsync(op, ex, Confirm);
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }

        if (response.Subscription is { } updated && SameHandle(updated.Product?.Handle, planHandle))
        {
            _logger.LogInformation("Switched Maxio subscription {SubscriptionId} to plan {Plan} for customer {Reference}.",
                subscriptionId, planHandle, customer.Reference);
            return updated;
        }

        return await SettleAmbiguousWriteAsync(op, null, Confirm);
    }

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionSummary> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken) =>
        RunAsync("cancel-subscription", async scope =>
            await _turns.TakeAsync(LockKey(customer), async () =>
            {
                var owned = await RequireOwnedSubscriptionAsync(customer, subscriptionId, scope.Read);
                if (owned.State == E.SubscriptionState.Canceled)
                {
                    return ToSummary(owned);   // already canceled: a repeat
                }

                var canceled = await CancelOnceAsync(customer, subscriptionId, scope);
                return ToSummary(canceled);
            }, scope.Read),
            cancellationToken);

    private async Task<M.Subscription> CancelOnceAsync(BillingCustomer customer, int subscriptionId, OperationScope scope)
    {
        const string op = "cancel-subscription";
        Task<M.Subscription?> Confirm(CancellationToken ct) =>
            ReadSubscriptionWhereAsync(subscriptionId, s => s.State == E.SubscriptionState.Canceled, ct);

        M.SubscriptionResponse response;
        try
        {
            // No schedule options: Maxio cancels immediately.
            response = await _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new M.CancellationRequest
                    {
                        Subscription = new M.CancellationOptions { CancellationMessage = CancellationMessage },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: scope.Write);
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            var errors = ex.Error.Match<IReadOnlyList<string>>(
                onCancelSubscriptionErrorResponse: body => body.Match<IReadOnlyList<string>>(
                    onErrorListResponseModel: m => m.Errors,
                    onSingleErrorResponseModel: m => new[] { m.Error },
                    otherwise: _ => Array.Empty<string>()),
                onNoContent: _ => Array.Empty<string>(),
                otherwise: ReadRawErrors);

            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new BillingException(BillingFailure.NotFound, "Subscription not found.");
            }

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // A 422 may mean "already canceled": the subscription in the target state is the answer.
                var already = await ConfirmAsync(op, Confirm);
                if (already is not null)
                {
                    return already;
                }

                throw Refused(op, errors);
            }

            throw Translate(op, ex);
        }
        catch (Exception ex) when (IsAmbiguous(ex, scope))
        {
            return await SettleAmbiguousWriteAsync(op, ex, Confirm);
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }

        if (response.Subscription is { } updated && updated.State == E.SubscriptionState.Canceled)
        {
            _logger.LogInformation("Canceled Maxio subscription {SubscriptionId} for customer {Reference}.", subscriptionId, customer.Reference);
            return updated;
        }

        return await SettleAmbiguousWriteAsync(op, null, Confirm);
    }

    // ---------------------------------------------------------------- customers

    /// <summary>
    /// Idempotent: one Maxio customer per eShopOnWeb user, keyed by the customer reference (Maxio allows one
    /// customer per reference). Must be called while holding the caller's turn.
    /// </summary>
    private async Task<M.Customer> EnsureCustomerAsync(BillingCustomer customer, OperationScope scope)
    {
        const string op = "create-customer";
        Task<M.Customer?> Confirm(CancellationToken ct) => FindCustomerAsync(customer.Reference, ct);

        var existing = await FindCustomerAsync(customer.Reference, scope.Read);
        if (existing is not null)
        {
            return existing;
        }

        M.CustomerResponse response;
        try
        {
            response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new M.CreateCustomerRequest
                    {
                        Customer = new M.CreateCustomer
                        {
                            FirstName = customer.FirstName,
                            LastName = customer.LastName,
                            Email = customer.Email,
                            Reference = customer.Reference,
                        },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: scope.Write);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var errors = ex.Error.Match<IReadOnlyList<string>>(
                onCustomerErrorResponseModel: m => m.Errors?.Match<IReadOnlyList<string>>(
                        onCustomerError: e => e.Customer is { } message ? new[] { message } : Array.Empty<string>(),
                        onListOfString: list => list,
                        otherwise: _ => Array.Empty<string>())
                    ?? Array.Empty<string>(),
                otherwise: ReadRawErrors);

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // The reference may already be taken (an earlier create that we never heard back from).
                var already = await ConfirmAsync(op, Confirm);
                if (already is not null)
                {
                    return already;
                }

                throw Refused(op, errors);
            }

            throw Translate(op, ex);
        }
        catch (Exception ex) when (IsAmbiguous(ex, scope))
        {
            return await SettleAmbiguousWriteAsync(op, ex, Confirm);
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }

        if (response.Customer.Id is null || response.Customer.Reference != customer.Reference)
        {
            return await SettleAmbiguousWriteAsync(op, null, Confirm);
        }

        _logger.LogInformation("Created Maxio customer {CustomerId} for reference {Reference}.", response.Customer.Id, customer.Reference);
        return response.Customer;
    }

    /// <summary>The caller's Maxio customer, or null when Maxio has none for the reference.</summary>
    private async Task<M.Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        M.CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate("read-customer", ex);
        }

        var found = response.Customer;
        if (found.Id is null || !string.Equals(found.Reference, reference, StringComparison.Ordinal))
        {
            _logger.LogError("Maxio customer lookup by reference returned a record that does not carry the requested reference.");
            throw new BillingException(BillingFailure.ProviderError, "The billing provider returned an unexpected customer record.");
        }

        return found;
    }

    // ---------------------------------------------------------------- subscription reads

    private async Task<IReadOnlyList<M.Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        IReadOnlyList<M.SubscriptionResponse> items;
        try
        {
            items = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);
        }
        catch (SdkException ex)
        {
            throw Translate("list-customer-subscriptions", ex);
        }

        return items
            .Select(i => i?.Subscription)
            .Where(s => s?.Id is not null)
            .Select(s => s!)
            .ToList();
    }

    /// <summary>
    /// Ownership: a subscription id is accepted only when it is one Maxio lists for the caller's own customer.
    /// </summary>
    private async Task<M.Subscription> RequireOwnedSubscriptionAsync(BillingCustomer customer, int subscriptionId, CancellationToken ct)
    {
        var maxioCustomer = await FindCustomerAsync(customer.Reference, ct);
        var owned = maxioCustomer is null
            ? null
            : (await ListSubscriptionsAsync(maxioCustomer.Id!.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);

        return owned ?? throw new BillingException(BillingFailure.NotFound, "Subscription not found.");
    }

    private async Task<M.Subscription?> FindLiveOnPlanAsync(int customerId, string planHandle, CancellationToken ct) =>
        FindLiveOnPlan(await ListSubscriptionsAsync(customerId, ct), planHandle);

    private async Task<M.Subscription?> ReadSubscriptionWhereAsync(int subscriptionId, Func<M.Subscription, bool> inTargetState, CancellationToken ct)
    {
        M.SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct);
        }
        catch (SdkException ex)
        {
            throw Translate("read-subscription", ex);
        }

        return response.Subscription is { } s && s.Id == subscriptionId && inTargetState(s) ? s : null;
    }

    private static M.Subscription? FindLiveOnPlan(IEnumerable<M.Subscription> subscriptions, string planHandle) =>
        subscriptions
            .Where(s => SameHandle(s.Product?.Handle, planHandle) && IsLive(s.State))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();

    /// <summary>A subscription the shopper still holds (anything but ended or never created).</summary>
    private static bool IsLive(E.SubscriptionState? state) =>
        state is not null &&
        state != E.SubscriptionState.Canceled &&
        state != E.SubscriptionState.Expired &&
        state != E.SubscriptionState.FailedToCreate;

    // ---------------------------------------------------------------- outcome handling

    /// <summary>
    /// Runs one public operation on its total budget. Reads use <see cref="OperationScope.Read"/> (budget +
    /// caller abort); writes use <see cref="OperationScope.Write"/> (budget only).
    /// </summary>
    private async Task<T> RunAsync<T>(string operation, Func<OperationScope, Task<T>> body, CancellationToken caller)
    {
        using var scope = new OperationScope(OperationBudget, caller);
        try
        {
            return await body(scope);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            _logger.LogError("Maxio operation {Operation} exceeded its {Budget} budget.", operation, OperationBudget);
            throw new BillingException(BillingFailure.ProviderUnavailable, "The billing provider did not answer in time. Please try again.");
        }
    }

    /// <summary>
    /// True when a write may have landed although we did not get its answer: the connection dropped, an attempt
    /// timed out, the budget ran out mid-call, or a 2xx body could not be read.
    /// </summary>
    private static bool IsAmbiguous(Exception ex, OperationScope scope) => ex switch
    {
        SdkConnectionException => true,   // includes SdkTimeoutException
        OperationCanceledException => scope.BudgetExpired,
        ResponseDeserializationException rde => (int)rde.StatusCode is >= 200 and < 300,
        _ => false,
    };

    /// <summary>
    /// After an ambiguous write: read once; a match is the success, no match means the outcome is unknown
    /// (504) — never a success, never a resend.
    /// </summary>
    private async Task<T> SettleAmbiguousWriteAsync<T>(string operation, Exception? cause, Func<CancellationToken, Task<T?>> confirm)
        where T : class
    {
        _logger.LogWarning(cause, "Maxio {Operation}: outcome not confirmed by the response; reading back to settle it.", operation);
        var confirmed = await ConfirmAsync(operation, confirm);
        if (confirmed is not null)
        {
            _logger.LogInformation("Maxio {Operation}: read-back confirmed the write took effect.", operation);
            return confirmed;
        }

        _logger.LogError("Maxio {Operation}: outcome unknown — the read-back did not find the expected result.", operation);
        throw new BillingException(BillingFailure.OutcomeUnknown,
            "The billing provider did not confirm the outcome of this request. Check your subscriptions before trying again.");
    }

    /// <summary>The reconciliation read, on its own short budget so an exhausted operation budget cannot skip it.</summary>
    private async Task<T?> ConfirmAsync<T>(string operation, Func<CancellationToken, Task<T?>> confirm) where T : class
    {
        using var cts = new CancellationTokenSource(ReconcileBudget);
        try
        {
            return await confirm(cts.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogError(ex, "Maxio {Operation}: the read-back failed.", operation);
            return null;
        }
    }

    private BillingException Refused(string operation, IReadOnlyList<string> errors)
    {
        _logger.LogWarning("Maxio refused {Operation} (HTTP 422): {Errors}", operation, string.Join(" | ", errors));
        return new BillingException(BillingFailure.Rejected, "The billing provider declined the request.", errors);
    }

    /// <summary>
    /// The one mapping from an SDK failure to a caller-facing <see cref="BillingException"/>. Our credentials,
    /// our quota and provider faults are never reported as the caller's fault.
    /// </summary>
    private BillingException Translate(string operation, SdkException ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde when (int)rde.StatusCode is >= 200 and < 300:
                _logger.LogError(ex, "Maxio {Operation}: response body could not be read (HTTP {Status}).", operation, (int)rde.StatusCode);
                return new BillingException(BillingFailure.ProviderError, "The billing provider returned a response that could not be processed.");

            case ApiException api when api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                _logger.LogError("Maxio {Operation}: credentials rejected (HTTP {Status}). Check Maxio:ApiKey and Maxio:Subdomain.", operation, (int)api.StatusCode);
                return new BillingException(BillingFailure.ProviderError, "The billing provider is not available.");

            case ApiException api when api.StatusCode == HttpStatusCode.TooManyRequests:
                _logger.LogWarning("Maxio {Operation}: rate limited (HTTP 429).", operation);
                return new BillingException(BillingFailure.ProviderUnavailable, "The billing provider is busy. Please try again shortly.");

            case ApiException api when api.StatusCode == HttpStatusCode.UnprocessableEntity:
                return Refused(operation, Array.Empty<string>());

            case ApiException api when (int)api.StatusCode >= 500:
                _logger.LogError("Maxio {Operation}: provider error (HTTP {Status}).", operation, (int)api.StatusCode);
                return new BillingException(BillingFailure.ProviderUnavailable, "The billing provider failed to process the request. Please try again later.");

            case ApiException api:
                _logger.LogError("Maxio {Operation}: unexpected HTTP {Status}.", operation, (int)api.StatusCode);
                return new BillingException(BillingFailure.ProviderError, "The billing provider rejected the request.");

            case SdkTimeoutException timeout:
                _logger.LogError(ex, "Maxio {Operation}: no answer within {Timeout}.", operation, timeout.Timeout);
                return new BillingException(BillingFailure.ProviderUnavailable, "The billing provider did not answer in time. Please try again.");

            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {Operation}: provider unreachable.", operation);
                return new BillingException(BillingFailure.ProviderUnavailable, "The billing provider is unreachable. Please try again later.");

            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Operation}: credentials missing.", operation);
                return new BillingException(BillingFailure.ProviderError, "The billing provider is not available.");

            default:
                _logger.LogError(ex, "Maxio {Operation}: unexpected SDK failure.", operation);
                return new BillingException(BillingFailure.ProviderError, "The billing provider is not available.");
        }
    }

    /// <summary>Best-effort read of Maxio's <c>errors</c>/<c>error</c> fields from an untyped error body.</summary>
    private static IReadOnlyList<string> ReadRawErrors(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsBytes());
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("errors", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    return list.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!)
                        .ToList();
                }

                if (root.TryGetProperty("error", out var single) && single.ValueKind == JsonValueKind.String)
                {
                    return new[] { single.GetString()! };
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (a gateway page, plain text): no provider reasons to report.
        }

        return Array.Empty<string>();
    }

    // ---------------------------------------------------------------- mapping

    private static string LockKey(BillingCustomer customer) => "billing:" + customer.Reference;

    private static bool SameHandle(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static SubscriptionPlan ToPlan(M.Product product) => new(
        Handle: product.Handle!,
        Name: product.Name ?? product.Handle!,
        Description: string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
        PriceInCents: product.PriceInCents,
        Price: product.PriceInCents / 100m,
        Interval: product.Interval,
        IntervalUnit: product.IntervalUnit?.ToString());

    private static SubscriptionSummary ToSummary(M.Subscription s)
    {
        var priceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents;
        var ended = s.State == E.SubscriptionState.Canceled || s.State == E.SubscriptionState.Expired;
        return new SubscriptionSummary(
            Id: s.Id!.Value,
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            PriceInCents: priceInCents,
            Price: priceInCents / 100m,
            Currency: s.Currency,
            State: s.State?.ToString() ?? "unknown",
            IsActive: s.State == E.SubscriptionState.Active || s.State == E.SubscriptionState.Trialing,
            // current_period_ends_at is when the next regularly scheduled charge happens; nothing is billed once ended.
            NextBillingAt: ended ? null : s.CurrentPeriodEndsAt ?? s.NextAssessmentAt,
            CanceledAt: s.CanceledAt,
            CreatedAt: s.CreatedAt);
    }

    /// <summary>The total budget of one public operation, and the two tokens derived from it.</summary>
    private sealed class OperationScope : IDisposable
    {
        private readonly CancellationTokenSource _budget;
        private readonly CancellationTokenSource _read;

        public OperationScope(TimeSpan budget, CancellationToken caller)
        {
            _budget = new CancellationTokenSource(budget);
            _read = CancellationTokenSource.CreateLinkedTokenSource(_budget.Token, caller);
        }

        /// <summary>For reads and waits: ends at the budget or when the caller goes away.</summary>
        public CancellationToken Read => _read.Token;

        /// <summary>For writes: ends only at the budget, so a caller hang-up never cuts a write mid-flight.</summary>
        public CancellationToken Write => _budget.Token;

        public bool BudgetExpired => _budget.IsCancellationRequested;

        public void Dispose()
        {
            _read.Dispose();
            _budget.Dispose();
        }
    }
}
