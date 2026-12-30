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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that talks to Maxio Advanced Billing. Reads keep the SDK's retries; every write goes out once
/// (<see cref="SendOnce"/>) and an ambiguous write (dropped connection, timeout, unreadable 2xx) is settled by a
/// read, never by sending it again.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Retries off: passed to every non-GET call so the SDK never resends a write.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        KeyedTurns turns,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _cache = cache;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var scope = NewScope(cancellationToken);
        return await GetCatalogAsync(scope);
    }

    private async Task<PlanCatalog> GetCatalogAsync(CallScope scope)
    {
        var cacheKey = "maxio-plan-catalog:" + _settings.ProductFamilyHandle;
        if (_cache.TryGetValue(cacheKey, out PlanCatalog? cached) && cached is not null)
            return cached;

        var catalog = await ReadAsync("ListProductsForProductFamily", scope, ListPlansAsync);
        if (_settings.PlanCatalogCacheSeconds > 0)
            _cache.Set(cacheKey, catalog, TimeSpan.FromSeconds(_settings.PlanCatalogCacheSeconds));
        return catalog;
    }

    private async Task<PlanCatalog> ListPlansAsync(CancellationToken ct)
    {
        var plans = new List<BillingPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages)
            {
                truncated = true;
                _logger.LogWarning("Maxio plan listing stopped at the {MaxPages}-page cap; the catalog is truncated.", MaxPlanPages);
                break;
            }

            IReadOnlyList<ProductResponse> products;
            try
            {
                products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlansPerPage,
                    },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // A deployment fault, not the caller's: Maxio:ProductFamilyHandle names no family on this site.
                _logger.LogError("Maxio product family configured as Maxio:ProductFamilyHandle was not found (HTTP 404).");
                throw new BillingException(502, "billing_catalog_unavailable", "The subscription plan catalog is unavailable.", ex);
            }

            foreach (var product in products.Select(p => p.Product))
            {
                if (product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                    continue;
                plans.Add(new BillingPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents ?? 0,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (products.Count < PlansPerPage)
                break;
        }

        return new PlanCatalog(plans, truncated);
    }

    /// <summary>Cross-operation invariant: a plan handle a caller sends must be one the family listing offers.</summary>
    private async Task<BillingPlan> RequireOfferedPlanAsync(string? planHandle, CallScope scope)
    {
        var handle = planHandle?.Trim();
        if (string.IsNullOrEmpty(handle))
            throw BillingException.BadRequest("plan_handle_required", "A plan handle is required.");

        var catalog = await GetCatalogAsync(scope);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null)
            return plan;
        if (catalog.Truncated)
            throw new BillingException(503, "plan_catalog_truncated", "The plan catalog could not be read completely; try again later.");
        throw BillingException.BadRequest("unknown_plan", $"'{handle}' is not an available subscription plan.");
    }

    // ---------------------------------------------------------------- my subscriptions

    public async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken)
    {
        using var scope = NewScope(cancellationToken);
        var found = await ReadAsync("ReadCustomerByReference", scope, ct => FindCustomerAsync(customer.Reference, ct));
        if (found?.Id is not int customerId)
            return [];

        var subscriptions = await ReadAsync("ListCustomerSubscriptions", scope, ct => ListSubscriptionsAsync(customerId, ct));
        return subscriptions.Select(ToBillingSubscription).OrderByDescending(s => s.Id).ToList();
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken)
    {
        using var scope = NewScope(cancellationToken);
        var plan = await RequireOfferedPlanAsync(planHandle, scope);

        // A double-click: the second copy waits for the first, then finds its subscription.
        return await _turns.TakeAsync("customer:" + customer.Reference, async () =>
        {
            var customerId = await EnsureCustomerAsync(customer, scope);

            var existing = FindLiveOnPlan(
                await ReadAsync("ListCustomerSubscriptions", scope, ct => ListSubscriptionsAsync(customerId, ct)),
                plan.Handle);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe repeat: Maxio customer {CustomerId} already holds live subscription {SubscriptionId} on plan {PlanHandle}.",
                    customerId, existing.Id, plan.Handle);
                return new SubscribeResult(ToBillingSubscription(existing), Created: false);
            }

            var collectionMethod = await GetInvoiceCollectionMethodAsync(scope);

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
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                // No card is captured: bill by invoice so Maxio does not try to charge a payment
                                // method at signup (with automatic collection the signup charge needs one).
                                PaymentCollectionMethod = collectionMethod,
                                // Defaulted members: leave them off the wire rather than send values nobody chose.
                                DeferSignup = null,
                                DunningCommunicationDelayEnabled = null,
                            },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: scope.WriteToken);
                created = response.Subscription;
            }
            catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var errors))
            {
                throw Refused("CreateSubscription", errors.Errors, ex);
            }
            catch (Exception ex) when (IsAmbiguousWrite(ex, scope))
            {
                _logger.LogWarning(ex, "CreateSubscription outcome unknown for Maxio customer {CustomerId}; reconciling.", customerId);
            }
            catch (SdkException ex)
            {
                throw Translate("CreateSubscription", ex);
            }

            if (created?.Id is not null && created.Product?.Handle == plan.Handle)
            {
                _logger.LogInformation("Created Maxio subscription {SubscriptionId} on plan {PlanHandle} for customer {CustomerId}.",
                    created.Id, plan.Handle, customerId);
                return new SubscribeResult(ToBillingSubscription(created), Created: true);
            }

            // Ambiguous: the read decides. We held the turn and saw no live subscription on this plan before the
            // write, so a live one now is the one this write created.
            var reconciled = await ReconcileAsync("ListCustomerSubscriptions", async ct =>
                FindLiveOnPlan(await ListSubscriptionsAsync(customerId, ct), plan.Handle));
            if (reconciled is not null)
                return new SubscribeResult(ToBillingSubscription(reconciled), Created: true);
            throw OutcomeUnknown("CreateSubscription");
        }, cancellationToken);
    }

    /// <summary>Repeat-safe: read by reference first; create only when none exists; settle ambiguity by reading again.</summary>
    private async Task<int> EnsureCustomerAsync(BillingCustomer customer, CallScope scope)
    {
        var found = await ReadAsync("ReadCustomerByReference", scope, ct => FindCustomerAsync(customer.Reference, ct));
        if (found?.Id is int existingId)
            return existingId;

        Exception? failure;
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = customer.FirstName,
                            LastName = customer.LastName,
                            Email = customer.Email,
                            // Maxio allows one customer per reference: this is the customer's identity key.
                            Reference = customer.Reference,
                        },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: scope.WriteToken);
            if (response.Customer.Id is int createdId)
            {
                _logger.LogInformation("Created Maxio customer {CustomerId} for an eShop user.", createdId);
                return createdId;
            }
            failure = null;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A 422 may be a create of the same reference that won a race (Maxio allows one per reference):
            // the read decides.
            failure = ex;
        }
        catch (Exception ex) when (IsAmbiguousWrite(ex, scope))
        {
            failure = ex;
        }
        catch (SdkException ex)
        {
            throw Translate("CreateCustomer", ex);
        }

        var reconciled = await ReconcileAsync("ReadCustomerByReference", ct => FindCustomerAsync(customer.Reference, ct));
        if (reconciled?.Id is int reconciledId)
            return reconciledId;

        if (failure is ApiException<CreateCustomerError> refused)
        {
            var messages = refused.Error.TryGetCustomerErrorResponseModel(out var body) ? CustomerErrorMessages(body) : [];
            throw Refused("CreateCustomer", messages, refused);
        }
        throw OutcomeUnknown("CreateCustomer");
    }

    // ---------------------------------------------------------------- switch

    public async Task<BillingSubscription> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string planHandle, CancellationToken cancellationToken)
    {
        using var scope = NewScope(cancellationToken);
        var plan = await RequireOfferedPlanAsync(planHandle, scope);

        return await _turns.TakeAsync("subscription:" + subscriptionId, async () =>
        {
            var owned = await RequireOwnedSubscriptionAsync(customer, subscriptionId, scope);
            if (owned.Product?.Handle == plan.Handle)
                return ToBillingSubscription(owned); // already on the target plan: the repeat's answer
            if (!IsLive(owned.State))
                throw BillingException.Conflict("subscription_not_active",
                    $"Subscription {subscriptionId} is {owned.State?.Value ?? "not active"}; only an active subscription can switch plans.");

            Subscription? updated = null;
            try
            {
                var response = await _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription
                            {
                                // Immediate product change; the new price applies from the next billing period.
                                ProductHandle = plan.Handle,
                                DeferSignup = null,
                            },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: scope.WriteToken);
                updated = response.Subscription;
            }
            catch (ApiException<UpdateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var errors))
            {
                throw Refused("UpdateSubscription", errors.Errors, ex);
            }
            catch (Exception ex) when (IsAmbiguousWrite(ex, scope))
            {
                _logger.LogWarning(ex, "UpdateSubscription outcome unknown for subscription {SubscriptionId}; reconciling.", subscriptionId);
            }
            catch (SdkException ex)
            {
                throw Translate("UpdateSubscription", ex);
            }

            if (updated?.Product?.Handle == plan.Handle)
            {
                _logger.LogInformation("Switched Maxio subscription {SubscriptionId} to plan {PlanHandle}.", subscriptionId, plan.Handle);
                return ToBillingSubscription(updated);
            }

            var reconciled = await ReconcileAsync("ReadSubscription", async ct =>
            {
                var current = await ReadSubscriptionAsync(subscriptionId, ct);
                return current?.Product?.Handle == plan.Handle ? current : null;
            });
            if (reconciled is not null)
                return ToBillingSubscription(reconciled);
            throw OutcomeUnknown("UpdateSubscription");
        }, cancellationToken);
    }

    // ---------------------------------------------------------------- cancel

    public async Task<BillingSubscription> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken)
    {
        using var scope = NewScope(cancellationToken);

        return await _turns.TakeAsync("subscription:" + subscriptionId, async () =>
        {
            var owned = await RequireOwnedSubscriptionAsync(customer, subscriptionId, scope);
            if (owned.State == SubscriptionState.Canceled)
                return ToBillingSubscription(owned); // already canceled: the repeat's answer
            if (owned.State == SubscriptionState.Expired || owned.State == SubscriptionState.FailedToCreate)
                throw BillingException.Conflict("subscription_not_active",
                    $"Subscription {subscriptionId} has already ended ({owned.State.Value}).");

            Subscription? canceled = null;
            ApiException<CancelSubscriptionError>? refusal = null;
            try
            {
                // No schedule options: Maxio cancels immediately.
                var response = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    requestOptions: SendOnce,
                    cancellationToken: scope.WriteToken);
                canceled = response.Subscription;
            }
            catch (ApiException<CancelSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
            {
                throw BillingException.NotFound("subscription_not_found", $"Subscription {subscriptionId} was not found.");
            }
            catch (ApiException<CancelSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // A 422 may be "already canceled" (a concurrent cancel): the read decides.
                refusal = ex;
            }
            catch (Exception ex) when (IsAmbiguousWrite(ex, scope))
            {
                _logger.LogWarning(ex, "CancelSubscription outcome unknown for subscription {SubscriptionId}; reconciling.", subscriptionId);
            }
            catch (SdkException ex)
            {
                throw Translate("CancelSubscription", ex);
            }

            if (canceled?.State == SubscriptionState.Canceled)
            {
                _logger.LogInformation("Canceled Maxio subscription {SubscriptionId}.", subscriptionId);
                return ToBillingSubscription(canceled);
            }

            var reconciled = await ReconcileAsync("ReadSubscription", async ct =>
            {
                var current = await ReadSubscriptionAsync(subscriptionId, ct);
                return current?.State == SubscriptionState.Canceled ? current : null;
            });
            if (reconciled is not null)
                return ToBillingSubscription(reconciled);

            if (refusal is not null)
            {
                var messages = refusal.Error.TryGetCancelSubscriptionErrorResponse(out var body) ? CancelErrorMessages(body) : [];
                throw Refused("CancelSubscription", messages, refusal);
            }
            throw OutcomeUnknown("CancelSubscription");
        }, cancellationToken);
    }

    // ---------------------------------------------------------------- reads

    /// <summary>
    /// The invoice-based collection method this site accepts: <c>remittance</c> on Relationship Invoicing sites,
    /// <c>invoice</c> on legacy statement-based sites (CollectionMethod docs). Read once and cached.
    /// </summary>
    private async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CallScope scope)
    {
        const string cacheKey = "maxio-invoice-collection-method";
        if (_cache.TryGetValue(cacheKey, out CollectionMethod? cached) && cached is not null)
            return cached;

        var site = await ReadAsync("ReadSite", scope, ct => _client.Sites.ReadSite(cancellationToken: ct));
        var method = site.Site.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
        _cache.Set(cacheKey, method, TimeSpan.FromHours(1));
        return method;
    }

    /// <summary>
    /// Cross-operation invariant: the route's subscription id must be one <c>ListCustomerSubscriptions</c> returns
    /// for the caller's own customer. Anything else is a 404 (never reveal another user's subscription).
    /// </summary>
    private async Task<Subscription> RequireOwnedSubscriptionAsync(BillingCustomer customer, int subscriptionId, CallScope scope)
    {
        var found = await ReadAsync("ReadCustomerByReference", scope, ct => FindCustomerAsync(customer.Reference, ct));
        if (found?.Id is int customerId)
        {
            var subscriptions = await ReadAsync("ListCustomerSubscriptions", scope, ct => ListSubscriptionsAsync(customerId, ct));
            var owned = subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null)
                return owned;
        }
        throw BillingException.NotFound("subscription_not_found", $"Subscription {subscriptionId} was not found.");
    }

    /// <summary>The customer with this reference, or null when Maxio answers 404. Any other error stands.</summary>
    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            var customer = response.Customer;
            return string.Equals(customer.Reference, reference, StringComparison.OrdinalIgnoreCase) ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var response = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return response
            .Select(r => r.Subscription)
            .Where(s => s?.Id is not null)
            .Select(s => s!)
            .ToList();
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct);
        return response.Subscription;
    }

    // ---------------------------------------------------------------- plumbing

    private static Subscription? FindLiveOnPlan(IEnumerable<Subscription> subscriptions, string planHandle) =>
        subscriptions
            .Where(s => IsLive(s.State) && s.Product?.Handle == planHandle)
            .OrderBy(s => s.Id)
            .FirstOrDefault();

    /// <summary>"Holds the plan": every state except the ended ones.</summary>
    private static bool IsLive(SubscriptionState? state) =>
        state is not null &&
        state != SubscriptionState.Canceled &&
        state != SubscriptionState.Expired &&
        state != SubscriptionState.FailedToCreate;

    private static BillingSubscription ToBillingSubscription(Subscription s)
    {
        var live = IsLive(s.State);
        return new BillingSubscription(
            s.Id ?? 0,
            s.State?.Value ?? "unknown",
            live,
            s.Product?.Handle,
            s.Product?.Name,
            s.ProductPriceInCents ?? s.Product?.PriceInCents,
            s.Currency,
            live ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            s.CurrentPeriodEndsAt,
            s.CanceledAt,
            s.CreatedAt);
    }

    private CallScope NewScope(CancellationToken requestAborted) =>
        new(TimeSpan.FromSeconds(_settings.CallBudgetSeconds), requestAborted);

    /// <summary>A read on the request's budget, linked to the caller's abort token; SDK failures become <see cref="BillingException"/>.</summary>
    private async Task<T> ReadAsync<T>(string operation, CallScope scope, Func<CancellationToken, Task<T>> call)
    {
        try
        {
            return await call(scope.ReadToken);
        }
        catch (OperationCanceledException ex) when (!scope.RequestAborted.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Operation} exceeded the {Budget}s call budget.", operation, _settings.CallBudgetSeconds);
            throw new BillingException(504, "billing_timeout", "The billing provider did not answer in time.", ex);
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
    }

    /// <summary>The read that settles an ambiguous write, on a fresh budget. Null when it proves nothing.</summary>
    private async Task<T?> ReconcileAsync<T>(string operation, Func<CancellationToken, Task<T?>> read) where T : class
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        try
        {
            return await read(cts.Token);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            _logger.LogError(ex, "Reconciliation read {Operation} failed.", operation);
            return null;
        }
    }

    /// <summary>
    /// A write whose outcome is unknown: no usable answer (connection dropped, timed out, budget spent) or a 2xx
    /// whose body could not be read. Never the caller's own abort: writes do not run on it.
    /// </summary>
    private static bool IsAmbiguousWrite(Exception ex, CallScope scope) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ResponseDeserializationException rde => (int)rde.StatusCode is >= 200 and < 300,
        OperationCanceledException => !scope.RequestAborted.IsCancellationRequested || scope.WriteToken.IsCancellationRequested,
        _ => false,
    };

    private BillingException OutcomeUnknown(string operation)
    {
        _logger.LogError("Maxio {Operation} outcome is unknown after reconciliation.", operation);
        return new BillingException(504, "outcome_unknown",
            "The billing provider did not confirm the change. Check your subscriptions before trying again.");
    }

    private BillingException Refused(string operation, IReadOnlyList<string> messages, Exception ex)
    {
        var detail = messages.Count > 0 ? string.Join(" ", messages) : "The billing provider refused the request.";
        _logger.LogWarning("Maxio {Operation} refused (HTTP 422): {Errors}", operation, detail);
        return new BillingException(422, "billing_refused", detail, ex);
    }

    /// <summary>The one ladder that turns any SDK failure into a caller-facing status.</summary>
    private BillingException Translate(string operation, SdkException ex) => ex switch
    {
        ApiException<RawError> api => FromStatus(operation, (int)api.StatusCode, api),
        // An unreadable error body: the provider still refused; only the detail was lost. Keep its status.
        ResponseDeserializationException rde when (int)rde.StatusCode >= 400 => FromStatus(operation, (int)rde.StatusCode, rde),
        ResponseDeserializationException rde => LogAndCreate(LogLevel.Error, operation, ex,
            502, "billing_unreadable", "The billing provider returned a response that could not be processed.", (int)rde.StatusCode),
        ApiException api => FromStatus(operation, (int)api.StatusCode, api),
        SdkTimeoutException => LogAndCreate(LogLevel.Error, operation, ex,
            504, "billing_timeout", "The billing provider did not answer in time.", null),
        SdkConnectionException => LogAndCreate(LogLevel.Error, operation, ex,
            502, "billing_unreachable", "The billing provider could not be reached.", null),
        AuthSchemeException => LogAndCreate(LogLevel.Critical, operation, ex,
            502, "billing_misconfigured", "Billing is temporarily unavailable.", null),
        _ => LogAndCreate(LogLevel.Error, operation, ex, 502, "billing_error", "Billing is temporarily unavailable.", null),
    };

    private BillingException FromStatus(string operation, int status, Exception ex) => status switch
    {
        // Our credentials or our quota: never the caller's fault.
        401 or 403 => LogAndCreate(LogLevel.Critical, operation, ex, 502, "billing_misconfigured", "Billing is temporarily unavailable.", status),
        429 => LogAndCreate(LogLevel.Warning, operation, ex, 503, "billing_throttled", "Billing is busy; try again shortly.", status),
        404 => LogAndCreate(LogLevel.Warning, operation, ex, 404, "not_found", "The billing record was not found.", status),
        422 => LogAndCreate(LogLevel.Warning, operation, ex, 422, "billing_refused", "The billing provider refused the request.", status),
        >= 400 and < 500 => LogAndCreate(LogLevel.Error, operation, ex, 502, "billing_rejected", "The billing provider rejected the request.", status),
        _ => LogAndCreate(LogLevel.Error, operation, ex, 502, "billing_unavailable", "The billing provider is unavailable.", status),
    };

    private BillingException LogAndCreate(LogLevel level, string operation, Exception ex, int status, string code, string message, int? providerStatus)
    {
        _logger.Log(level, ex, "Maxio {Operation} failed (provider status {ProviderStatus}) -> {Status} {Code}.",
            operation, providerStatus, status, code);
        return new BillingException(status, code, message, ex);
    }

    private static IReadOnlyList<string> CustomerErrorMessages(CustomerErrorResponseModel body)
    {
        if (body.Errors is null) return [];
        if (body.Errors.TryGetListOfString(out var list)) return list;
        if (body.Errors.TryGetCustomerError(out var single) && !string.IsNullOrWhiteSpace(single.Customer)) return [single.Customer];
        return [];
    }

    private static IReadOnlyList<string> CancelErrorMessages(MaxioAdvancedBilling.Models.AnyOf.CancelSubscriptionErrorResponse body)
    {
        if (body.TryGetErrorListResponseModel(out var list)) return list.Errors;
        if (body.TryGetSingleErrorResponseModel(out var single)) return [single.Error];
        return [];
    }

    /// <summary>
    /// The budget for one inbound request: reads run on it linked to the caller's abort token; writes run on the
    /// budget alone so a caller hanging up never cuts a write after Maxio may have acted.
    /// </summary>
    private sealed class CallScope : IDisposable
    {
        private readonly CancellationTokenSource _budget;
        private readonly CancellationTokenSource _read;

        public CallScope(TimeSpan budget, CancellationToken requestAborted)
        {
            RequestAborted = requestAborted;
            _budget = new CancellationTokenSource(budget);
            _read = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, _budget.Token);
        }

        public CancellationToken RequestAborted { get; }
        public CancellationToken ReadToken => _read.Token;
        public CancellationToken WriteToken => _budget.Token;

        public void Dispose()
        {
            _read.Dispose();
            _budget.Dispose();
        }
    }
}
