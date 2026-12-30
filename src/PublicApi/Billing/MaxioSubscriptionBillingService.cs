using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mx = MaxioAdvancedBilling;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing.
/// <list type="bullet">
/// <item>Reads keep the SDK client's retries; every write is sent exactly once (<see cref="WriteOnce"/>).</item>
/// <item>Each repeatable write reads first (a match is the success), and after an unknown outcome (dropped connection,
///       timeout, unreadable 2xx) reads once more; no match is reported as 503 <c>outcome_unknown</c>, never as success.</item>
/// <item>Each public call runs under one total budget (<see cref="TotalBudget"/>); reads are also cancelled when the
///       caller disconnects, writes are not.</item>
/// </list>
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Total time one public operation may spend talking to Maxio.</summary>
    internal static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(30);

    /// <summary>Fresh budget for the single reconciliation read after an unknown write outcome.</summary>
    internal static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(15);

    /// <summary>Retries off: a write goes out once; the SDK never resends it.</summary>
    private static readonly Mx.Core.RequestOptions WriteOnce = new() { MaxRetries = 0 };

    private const int PlansPerPage = 200;          // Maxio's maximum page size
    private const int MaxPlanPages = 10;           // backstop: never walk more than 2,000 products
    private static readonly TimeSpan PlanCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SiteCacheTtl = TimeSpan.FromMinutes(30);
    private const string SiteCollectionMethodCacheKey = "maxio:site:invoice-collection-method";

    private readonly Mx.MaxioAdvancedBillingClient _client;
    private readonly KeyedTurns _turns;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly string _productFamilyId;
    private readonly string _planCacheKey;

    public MaxioSubscriptionBillingService(
        Mx.MaxioAdvancedBillingClient client,
        KeyedTurns turns,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _turns = turns;
        _cache = cache;
        _logger = logger;
        var familyHandle = settings.Value.ProductFamilyHandle!.Trim();
        _productFamilyId = "handle:" + familyHandle;
        _planCacheKey = "maxio:plans:" + familyHandle;
    }

    // ------------------------------------------------------------------ public surface

    public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        Boundary("list-plans", CallBudget.ForRead(cancellationToken), budget => GetPlanCatalogAsync(budget));

    public Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken) =>
        Boundary("list-subscriptions", CallBudget.ForRead(cancellationToken), async budget =>
        {
            var customerId = await FindCustomerIdAsync(customer.Reference, budget);
            if (customerId is null)
                return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();

            var subscriptions = await ListSubscriptionsAsync(customerId.Value, budget);
            return subscriptions.Select(ToDto).OrderByDescending(s => s.Id).ToList();
        });

    public Task<SubscribeOutcome> SubscribeAsync(BillingCustomer customer, string planHandle) =>
        Boundary("subscribe", CallBudget.ForWrite(), async budget =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, budget);

            return await _turns.TakeAsync("customer:" + customer.Reference, async () =>
            {
                var customerId = await EnsureCustomerAsync(customer, budget);

                // Repeat check: a live subscription to this plan already held by this customer is the answer.
                var held = FindHeldSubscription(await ListSubscriptionsAsync(customerId, budget), plan.Handle);
                if (held is not null)
                {
                    _logger.LogInformation("Subscribe: customer {CustomerId} already holds subscription {SubscriptionId} on plan {PlanHandle}; nothing created.",
                        customerId, held.Id, plan.Handle);
                    return new SubscribeOutcome(ToDto(held), Created: false);
                }

                // eShopOnWeb captures no card, so the subscription is invoice-billed: the shopper pays invoices
                // rather than being charged automatically. The valid method depends on the site's architecture.
                var collectionMethod = await GetInvoiceCollectionMethodAsync(budget);

                try
                {
                    var request = new Mx.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new Mx.Models.CreateSubscriptionRequest
                        {
                            Subscription = new Mx.Models.CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = collectionMethod,
                            },
                        },
                    };

                    var response = await Call("CreateSubscription", budget, async ct =>
                    {
                        try
                        {
                            return await _client.Subscriptions.CreateSubscription(request, WriteOnce, ct);
                        }
                        catch (Mx.Core.Exceptions.ApiException<Mx.Errors.CreateSubscriptionError> ex)
                        {
                            throw ex.Error.Match(
                                onErrorListResponseModel: body => MaxioCallException.FromStatus("CreateSubscription", ex.StatusCode, JoinErrors(body.Errors), JoinErrors(body.Errors) ?? "", ex),
                                otherwise: raw => MaxioCallException.FromStatus("CreateSubscription", ex.StatusCode, null, Clip(raw.ReadAsString()), ex));
                        }
                    });

                    var created = response.Subscription;
                    if (created?.Id is null)
                        throw MaxioCallException.Unknown("CreateSubscription", "2xx without a subscription id");

                    _logger.LogInformation("Subscribe: created subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle} (state {State}).",
                        created.Id, customerId, plan.Handle, created.State?.Value);
                    return new SubscribeOutcome(ToDto(created), Created: true);
                }
                catch (MaxioCallException e) when (e.Kind == MaxioFailureKind.Unknown)
                {
                    // The subscription may exist. Settle it with one read; never send the create again.
                    var landed = await TryReconcileAsync("CreateSubscription",
                        async b => FindHeldSubscription(await ListSubscriptionsAsync(customerId, b), plan.Handle));
                    if (landed is not null)
                    {
                        _logger.LogWarning("Subscribe: create outcome was unknown ({Detail}); reconciliation found subscription {SubscriptionId}.", e.LogDetail, landed.Id);
                        return new SubscribeOutcome(ToDto(landed), Created: true);
                    }

                    throw OutcomeUnknown("subscription", e);
                }
            }, budget.Token);
        });

    public Task<ChangeOutcome> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string newPlanHandle) =>
        Boundary("switch-plan", CallBudget.ForWrite(), async budget =>
        {
            var plan = await RequireOfferedPlanAsync(newPlanHandle, budget);

            return await _turns.TakeAsync("subscription:" + subscriptionId, async () =>
            {
                var current = await RequireOwnedSubscriptionAsync(customer, subscriptionId, budget);

                // Repeat check: already on the target plan is the answer (and migrating to the current product would fail).
                if (IsOnPlan(current, plan.Handle))
                {
                    _logger.LogInformation("Switch: subscription {SubscriptionId} is already on plan {PlanHandle}.", subscriptionId, plan.Handle);
                    return new ChangeOutcome(ToDto(current), Changed: false);
                }

                if (!(current.State == Mx.Models.Enums.SubscriptionState.Active || current.State == Mx.Models.Enums.SubscriptionState.Trialing))
                {
                    throw new SubscriptionBillingException(409, "subscription_not_switchable",
                        $"Subscription {subscriptionId} is '{current.State?.Value ?? "unknown"}'; only active or trialing subscriptions can change plan.");
                }

                try
                {
                    var request = new Mx.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new Mx.Models.SubscriptionProductMigrationRequest
                        {
                            Migration = new Mx.Models.SubscriptionProductMigration
                            {
                                ProductHandle = plan.Handle,
                                // Keep the current billing period and prorate the difference, rather than resetting the
                                // period to today and charging the new plan's full price.
                                PreservePeriod = true,
                            },
                        },
                    };

                    var response = await Call("MigrateSubscriptionProduct", budget, async ct =>
                    {
                        try
                        {
                            return await _client.SubscriptionProducts.MigrateSubscriptionProduct(request, WriteOnce, ct);
                        }
                        catch (Mx.Core.Exceptions.ApiException<Mx.Errors.MigrateSubscriptionProductError> ex)
                        {
                            throw ex.Error.Match(
                                onErrorListResponseModel: body => MaxioCallException.FromStatus("MigrateSubscriptionProduct", ex.StatusCode, JoinErrors(body.Errors), JoinErrors(body.Errors) ?? "", ex),
                                otherwise: raw => MaxioCallException.FromStatus("MigrateSubscriptionProduct", ex.StatusCode, null, Clip(raw.ReadAsString()), ex));
                        }
                    });

                    var migrated = response.Subscription;
                    if (migrated?.Id is null)
                        throw MaxioCallException.Unknown("MigrateSubscriptionProduct", "2xx without a subscription");

                    if (!IsOnPlan(migrated, plan.Handle))
                    {
                        // Accepted, but the returned record does not show the new plan: confirm with a fresh read.
                        migrated = await ReadSubscriptionAsync(subscriptionId, budget);
                        if (!IsOnPlan(migrated, plan.Handle))
                            throw MaxioCallException.Unacceptable("MigrateSubscriptionProduct", "migration accepted but subscription is not on the target product");
                    }

                    _logger.LogInformation("Switch: subscription {SubscriptionId} moved to plan {PlanHandle}.", subscriptionId, plan.Handle);
                    return new ChangeOutcome(ToDto(migrated), Changed: true);
                }
                catch (MaxioCallException e) when (e.Kind == MaxioFailureKind.Unknown)
                {
                    var after = await TryReconcileAsync("MigrateSubscriptionProduct", async b => (Mx.Models.Subscription?)await ReadSubscriptionAsync(subscriptionId, b));
                    if (after is not null && IsOnPlan(after, plan.Handle))
                    {
                        _logger.LogWarning("Switch: migrate outcome was unknown ({Detail}); reconciliation shows subscription {SubscriptionId} on {PlanHandle}.", e.LogDetail, subscriptionId, plan.Handle);
                        return new ChangeOutcome(ToDto(after), Changed: true);
                    }

                    throw OutcomeUnknown("plan switch", e);
                }
            }, budget.Token);
        });

    public Task<ChangeOutcome> CancelAsync(BillingCustomer customer, int subscriptionId) =>
        Boundary("cancel", CallBudget.ForWrite(), async budget =>
        {
            return await _turns.TakeAsync("subscription:" + subscriptionId, async () =>
            {
                var current = await RequireOwnedSubscriptionAsync(customer, subscriptionId, budget);

                // Repeat check: already canceled is the answer.
                if (current.State == Mx.Models.Enums.SubscriptionState.Canceled)
                {
                    _logger.LogInformation("Cancel: subscription {SubscriptionId} is already canceled.", subscriptionId);
                    return new ChangeOutcome(ToDto(current), Changed: false);
                }

                if (IsEnded(current.State))
                {
                    throw new SubscriptionBillingException(409, "subscription_ended",
                        $"Subscription {subscriptionId} has already ended (state '{current.State?.Value}').");
                }

                try
                {
                    // No body: omitting the scheduling fields cancels immediately.
                    var request = new Mx.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId };

                    var response = await Call("CancelSubscription", budget, async ct =>
                    {
                        try
                        {
                            return await _client.SubscriptionStatus.CancelSubscription(request, WriteOnce, ct);
                        }
                        catch (Mx.Core.Exceptions.ApiException<Mx.Errors.CancelSubscriptionError> ex)
                        {
                            throw ex.Error.Match(
                                onCancelSubscriptionErrorResponse: body =>
                                {
                                    var text = body.Match(
                                        onErrorListResponseModel: list => JoinErrors(list.Errors),
                                        onSingleErrorResponseModel: single => single.Error,
                                        otherwise: raw => (string?)null);
                                    return MaxioCallException.FromStatus("CancelSubscription", ex.StatusCode, text, text ?? "unrecognized 422 body", ex);
                                },
                                onNoContent: raw => MaxioCallException.FromStatus("CancelSubscription", ex.StatusCode, null, "404", ex),
                                otherwise: raw => MaxioCallException.FromStatus("CancelSubscription", ex.StatusCode, null, Clip(raw.ReadAsString()), ex));
                        }
                    });

                    var canceled = response.Subscription;
                    if (canceled?.Id is null)
                        throw MaxioCallException.Unknown("CancelSubscription", "2xx without a subscription");

                    if (canceled.State != Mx.Models.Enums.SubscriptionState.Canceled)
                    {
                        canceled = await ReadSubscriptionAsync(subscriptionId, budget);
                        if (canceled.State != Mx.Models.Enums.SubscriptionState.Canceled)
                            throw MaxioCallException.Unacceptable("CancelSubscription", $"cancel accepted but state is '{canceled.State?.Value}'");
                    }

                    _logger.LogInformation("Cancel: subscription {SubscriptionId} canceled.", subscriptionId);
                    return new ChangeOutcome(ToDto(canceled), Changed: true);
                }
                catch (MaxioCallException e) when (e.Kind == MaxioFailureKind.Unknown
                                                   || (e.Kind == MaxioFailureKind.Rejected && e.StatusCode == HttpStatusCode.UnprocessableEntity))
                {
                    // Unknown outcome, or a refusal that may mean "already canceled" (a concurrent cancel elsewhere): read once.
                    var after = await TryReconcileAsync("CancelSubscription", async b => (Mx.Models.Subscription?)await ReadSubscriptionAsync(subscriptionId, b));
                    if (after is not null && after.State == Mx.Models.Enums.SubscriptionState.Canceled)
                    {
                        _logger.LogWarning("Cancel: {Kind} on cancel ({Detail}); reconciliation shows subscription {SubscriptionId} canceled.", e.Kind, e.LogDetail, subscriptionId);
                        return new ChangeOutcome(ToDto(after), Changed: true);
                    }

                    if (e.Kind == MaxioFailureKind.Unknown)
                        throw OutcomeUnknown("cancellation", e);
                    throw;
                }
            }, budget.Token);
        });

    // ------------------------------------------------------------------ plans

    private async Task<PlanCatalog> GetPlanCatalogAsync(CallBudget budget)
    {
        if (_cache.TryGetValue(_planCacheKey, out PlanCatalog? cached) && cached is not null)
            return cached;

        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages)
            {
                truncated = true;
                _logger.LogWarning("Plan catalog for {ProductFamily} exceeds {MaxPages} pages of {PerPage}; the list is truncated.", _productFamilyId, MaxPlanPages, PlansPerPage);
                break;
            }

            var request = new Mx.Requests.ProductFamilies.ListProductsForProductFamilyRequest
            {
                ProductFamilyId = _productFamilyId,
                Page = page,
                PerPage = PlansPerPage,
            };

            var items = await Call("ListProductsForProductFamily", budget, async ct =>
            {
                try
                {
                    return await _client.ProductFamilies.ListProductsForProductFamily(request, cancellationToken: ct);
                }
                catch (Mx.Core.Exceptions.ApiException<Mx.Errors.ListProductsForProductFamilyError> ex)
                {
                    throw ex.Error.Match(
                        onString: text => MaxioCallException.FromStatus("ListProductsForProductFamily", ex.StatusCode, null, Clip(text), ex),
                        otherwise: raw => MaxioCallException.FromStatus("ListProductsForProductFamily", ex.StatusCode, null, Clip(raw.ReadAsString()), ex));
                }
            });

            foreach (var item in items)
            {
                var product = item?.Product;
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                    continue;

                plans.Add(new SubscriptionPlanDto(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    ToAmount(product.PriceInCents),
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < PlansPerPage)
                break;
        }

        var catalog = new PlanCatalog(plans, truncated);
        _cache.Set(_planCacheKey, catalog, PlanCacheTtl);
        return catalog;
    }

    /// <summary>The plan handle must be one the configured family offers (invariant: write ← ListProductsForProductFamily).</summary>
    private async Task<SubscriptionPlanDto> RequireOfferedPlanAsync(string planHandle, CallBudget budget)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionBillingException(400, "plan_handle_required", "A plan handle is required.");

        var catalog = await GetPlanCatalogAsync(budget);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null)
            return plan;

        if (catalog.Truncated)
            throw new SubscriptionBillingException(422, "plan_unverifiable",
                $"Plan '{planHandle}' could not be confirmed: the plan catalog is larger than this service reads.");

        throw new SubscriptionBillingException(422, "plan_not_offered", $"Plan '{planHandle}' is not an available subscription plan.");
    }

    // ------------------------------------------------------------------ site

    /// <summary>
    /// The invoice-based (no card required) payment collection method valid for this site's architecture:
    /// <c>remittance</c> on Relationship Invoicing sites, <c>invoice</c> on legacy statement-based sites.
    /// </summary>
    private async Task<Mx.Models.Enums.CollectionMethod> GetInvoiceCollectionMethodAsync(CallBudget budget)
    {
        if (_cache.TryGetValue(SiteCollectionMethodCacheKey, out Mx.Models.Enums.CollectionMethod? cached) && cached is not null)
            return cached;

        var response = await Call("ReadSite", budget, ct => _client.Sites.ReadSite(cancellationToken: ct));
        var relationshipInvoicing = response.Site?.RelationshipInvoicingEnabled
            ?? throw MaxioCallException.Unacceptable("ReadSite", "site did not report relationship_invoicing_enabled");

        var method = relationshipInvoicing
            ? Mx.Models.Enums.CollectionMethod.Remittance
            : Mx.Models.Enums.CollectionMethod.Invoice;
        _cache.Set(SiteCollectionMethodCacheKey, method, SiteCacheTtl);
        return method;
    }

    // ------------------------------------------------------------------ customers

    /// <summary>The Maxio customer id for <paramref name="reference"/>, or null when there is none. Never creates.</summary>
    private async Task<int?> FindCustomerIdAsync(string reference, CallBudget budget)
    {
        var request = new Mx.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference };

        return await Call("ReadCustomerByReference", budget, async ct =>
        {
            Mx.Models.CustomerResponse response;
            try
            {
                response = await _client.Customers.ReadCustomerByReference(request, cancellationToken: ct);
            }
            catch (Mx.Core.Exceptions.ApiException<Mx.Core.ErrorResponse.RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return (int?)null;
            }

            var found = response.Customer;
            if (found?.Id is null || !string.Equals(found.Reference, reference, StringComparison.OrdinalIgnoreCase))
                throw MaxioCallException.Unacceptable("ReadCustomerByReference", "lookup returned a customer that does not carry the requested reference");

            return found.Id;
        });
    }

    /// <summary>Find-or-create of the shopper's Maxio customer. Caller holds the shopper's turn.</summary>
    private async Task<int> EnsureCustomerAsync(BillingCustomer customer, CallBudget budget)
    {
        var existing = await FindCustomerIdAsync(customer.Reference, budget);
        if (existing is not null)
            return existing.Value;

        try
        {
            var request = new Mx.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new Mx.Models.CreateCustomerRequest
                {
                    Customer = new Mx.Models.CreateCustomer
                    {
                        FirstName = customer.FirstName,
                        LastName = customer.LastName,
                        Email = customer.Email,
                        Reference = customer.Reference,
                    },
                },
            };

            var response = await Call("CreateCustomer", budget, async ct =>
            {
                try
                {
                    return await _client.Customers.CreateCustomer(request, WriteOnce, ct);
                }
                catch (Mx.Core.Exceptions.ApiException<Mx.Errors.CreateCustomerError> ex)
                {
                    throw ex.Error.Match(
                        onCustomerErrorResponseModel: body =>
                        {
                            var text = body.Errors?.Match(
                                onCustomerError: e => e.Customer,
                                onListOfString: list => JoinErrors(list),
                                otherwise: raw => (string?)null);
                            return MaxioCallException.FromStatus("CreateCustomer", ex.StatusCode, text, text ?? "unrecognized 422 body", ex);
                        },
                        otherwise: raw => MaxioCallException.FromStatus("CreateCustomer", ex.StatusCode, null, Clip(raw.ReadAsString()), ex));
                }
            });

            var id = response.Customer?.Id;
            if (id is null)
                throw MaxioCallException.Unknown("CreateCustomer", "2xx without a customer id");

            _logger.LogInformation("Created Maxio customer {CustomerId} for a shopper.", id);
            return id.Value;
        }
        catch (MaxioCallException e) when (e.Kind == MaxioFailureKind.Unknown
                                           || (e.Kind == MaxioFailureKind.Rejected && e.StatusCode == HttpStatusCode.UnprocessableEntity))
        {
            // Unknown outcome, or a refusal that may mean "reference already taken" (created concurrently): read once.
            var found = await TryReconcileAsync<int?>("CreateCustomer", b => FindCustomerIdAsync(customer.Reference, b));
            if (found is not null)
            {
                _logger.LogWarning("CreateCustomer {Kind} ({Detail}); reconciliation found customer {CustomerId}.", e.Kind, e.LogDetail, found);
                return found.Value;
            }

            if (e.Kind == MaxioFailureKind.Unknown)
                throw OutcomeUnknown("customer account", e);
            throw;
        }
    }

    // ------------------------------------------------------------------ subscriptions

    private async Task<IReadOnlyList<Mx.Models.Subscription>> ListSubscriptionsAsync(int customerId, CallBudget budget)
    {
        var request = new Mx.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId };
        var items = await Call("ListCustomerSubscriptions", budget,
            ct => _client.Customers.ListCustomerSubscriptions(request, cancellationToken: ct));

        return items
            .Select(i => i?.Subscription)
            .Where(s => s?.Id is not null)
            .Select(s => s!)
            .ToList();
    }

    private async Task<Mx.Models.Subscription> ReadSubscriptionAsync(int subscriptionId, CallBudget budget)
    {
        var request = new Mx.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId };
        var response = await Call("ReadSubscription", budget,
            ct => _client.Subscriptions.ReadSubscription(request, cancellationToken: ct));

        var subscription = response.Subscription;
        if (subscription?.Id is null)
            throw MaxioCallException.Unacceptable("ReadSubscription", "2xx without a subscription");
        return subscription;
    }

    /// <summary>
    /// The subscription, provided it belongs to the caller's own Maxio customer (invariant: id ← ListCustomerSubscriptions).
    /// Anything else, including a caller with no Maxio customer, is a 404 so ids of other shoppers are not disclosed.
    /// </summary>
    private async Task<Mx.Models.Subscription> RequireOwnedSubscriptionAsync(BillingCustomer customer, int subscriptionId, CallBudget budget)
    {
        var customerId = await FindCustomerIdAsync(customer.Reference, budget);
        var owned = customerId is null
            ? null
            : (await ListSubscriptionsAsync(customerId.Value, budget)).FirstOrDefault(s => s.Id == subscriptionId);

        return owned ?? throw new SubscriptionBillingException(404, "subscription_not_found", $"Subscription {subscriptionId} was not found.");
    }

    private static Mx.Models.Subscription? FindHeldSubscription(IEnumerable<Mx.Models.Subscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => IsOnPlan(s, planHandle) && !IsEnded(s.State));

    private static bool IsOnPlan(Mx.Models.Subscription subscription, string planHandle) =>
        string.Equals(subscription.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase);

    /// <summary>Maxio's "End of Life" states. Anything else, including a state this SDK does not know, counts as held.</summary>
    private static bool IsEnded(Mx.Models.Enums.SubscriptionState? state) =>
        state is not null
        && (state == Mx.Models.Enums.SubscriptionState.Canceled
            || state == Mx.Models.Enums.SubscriptionState.Expired
            || state == Mx.Models.Enums.SubscriptionState.FailedToCreate
            || state == Mx.Models.Enums.SubscriptionState.OnHold
            || state == Mx.Models.Enums.SubscriptionState.Suspended
            || state == Mx.Models.Enums.SubscriptionState.TrialEnded);

    private static SubscriptionDto ToDto(Mx.Models.Subscription s)
    {
        var cents = s.Product?.PriceInCents ?? s.ProductPriceInCents;
        var isActive = s.State == Mx.Models.Enums.SubscriptionState.Active || s.State == Mx.Models.Enums.SubscriptionState.Trialing;
        return new SubscriptionDto(
            s.Id!.Value,
            s.Product?.Handle,
            s.Product?.Name,
            ToAmount(cents),
            cents,
            s.Product?.Interval,
            s.Product?.IntervalUnit?.Value,
            s.State?.Value ?? "unknown",
            isActive,
            IsEnded(s.State) ? null : s.CurrentPeriodEndsAt ?? s.NextAssessmentAt,
            s.CanceledAt);
    }

    // ------------------------------------------------------------------ call plumbing & error boundary

    /// <summary>
    /// Runs one SDK call and converts every SDK failure into <see cref="MaxioCallException"/>. Typed (Case A) bodies are
    /// converted inside <paramref name="call"/>, where the concrete error type is known; this ladder covers the rest.
    /// </summary>
    private static async Task<T> Call<T>(string operation, CallBudget budget, Func<CancellationToken, Task<T>> call)
    {
        try
        {
            return await call(budget.Token);
        }
        catch (MaxioCallException)
        {
            throw;
        }
        catch (Mx.Core.Exceptions.ApiException<Mx.Core.ErrorResponse.RawError> ex)
        {
            throw MaxioCallException.FromStatus(operation, ex.StatusCode, null, Clip(ex.Error.ReadAsString()), ex);
        }
        catch (Mx.Core.Exceptions.ResponseDeserializationException ex)
        {
            // An unreadable 2xx is an unknown outcome; an unreadable error body is still the provider's refusal.
            var code = (int)ex.StatusCode;
            throw code is >= 200 and < 300
                ? MaxioCallException.Unknown(operation, $"unreadable {code} body for {ex.TargetType?.Name}", ex)
                : MaxioCallException.FromStatus(operation, ex.StatusCode, null, $"unreadable error body for {ex.TargetType?.Name}", ex);
        }
        catch (Mx.Core.Exceptions.ApiException ex)
        {
            throw MaxioCallException.FromStatus(operation, ex.StatusCode, null, "untyped API error", ex);
        }
        catch (Mx.Core.Exceptions.SdkTimeoutException ex)
        {
            throw MaxioCallException.Unknown(operation, $"no response within {ex.Timeout}", ex);
        }
        catch (Mx.Core.Exceptions.SdkConnectionException ex)
        {
            throw MaxioCallException.Unknown(operation, "connection failed", ex);
        }
        catch (Mx.Core.Exceptions.AuthSchemeException ex)
        {
            throw new MaxioCallException(operation, MaxioFailureKind.Misconfigured, null, null, "credentials missing or not applicable", ex);
        }
        catch (OperationCanceledException ex) when (budget.Expired)
        {
            throw MaxioCallException.Unknown(operation, $"call budget of {budget.Limit} exhausted", ex);
        }
    }

    /// <summary>The one place an internal failure becomes the caller-facing <see cref="SubscriptionBillingException"/>.</summary>
    private async Task<T> Boundary<T>(string action, CallBudget budget, Func<CallBudget, Task<T>> work)
    {
        using (budget)
        {
            try
            {
                return await work(budget);
            }
            catch (SubscriptionBillingException e)
            {
                if (e.StatusCode >= 500)
                    _logger.LogError(e.InnerException, "Billing {Action} failed: {ErrorCode}.", action, e.ErrorCode);
                else
                    _logger.LogInformation("Billing {Action} refused: {ErrorCode} ({Status}).", action, e.ErrorCode, e.StatusCode);
                throw;
            }
            catch (MaxioCallException e)
            {
                var mapped = ToCallerError(e);
                if (mapped.StatusCode >= 500)
                    _logger.LogError(e.InnerException, "Billing {Action}: Maxio {Operation} {Kind} HTTP {Status}: {Detail}", action, e.Operation, e.Kind, (int?)e.StatusCode, e.LogDetail);
                else
                    _logger.LogWarning("Billing {Action}: Maxio {Operation} {Kind} HTTP {Status}: {Detail}", action, e.Operation, e.Kind, (int?)e.StatusCode, e.LogDetail);
                throw mapped;
            }
            catch (OperationCanceledException e) when (budget.Expired)
            {
                _logger.LogError("Billing {Action} exceeded its {Budget} budget.", action, budget.Limit);
                throw new SubscriptionBillingException(504, "billing_timeout", "The billing provider did not respond in time. Please try again.", e);
            }
        }
    }

    private static SubscriptionBillingException ToCallerError(MaxioCallException e)
    {
        var status = (int?)e.StatusCode;
        return e.Kind switch
        {
            MaxioFailureKind.Unknown => new SubscriptionBillingException(503, "billing_unavailable",
                "The billing provider could not be reached. Please try again.", e),
            MaxioFailureKind.Misconfigured => new SubscriptionBillingException(502, "billing_misconfigured",
                "Billing is temporarily unavailable.", e),
            MaxioFailureKind.Rejected when status is 401 or 403 => new SubscriptionBillingException(502, "billing_misconfigured",
                "Billing is temporarily unavailable.", e),
            MaxioFailureKind.Rejected when status is 429 => new SubscriptionBillingException(503, "billing_throttled",
                "The billing provider is busy. Please try again in a few minutes.", e),
            MaxioFailureKind.Rejected when status is 400 or 409 or 422 => new SubscriptionBillingException(422, "billing_rejected",
                e.ProviderMessage ?? "The billing provider rejected the request.", e),
            MaxioFailureKind.NotFound when e.Operation == "ListProductsForProductFamily" => new SubscriptionBillingException(502, "billing_catalog_missing",
                "The subscription plan catalog is not available.", e),
            MaxioFailureKind.NotFound => new SubscriptionBillingException(404, "not_found",
                "The requested billing record was not found.", e),
            _ => new SubscriptionBillingException(502, "billing_provider_error",
                "The billing provider returned an error. Please try again later.", e),
        };
    }

    /// <summary>
    /// The single read that settles a write whose outcome is unknown (or whose refusal may mean "already done"),
    /// on a fresh budget. A read that itself fails yields null: the write's error then stands, never a success.
    /// </summary>
    private async Task<T?> TryReconcileAsync<T>(string operation, Func<CallBudget, Task<T?>> read)
    {
        using var budget = CallBudget.ForReconcile();
        try
        {
            return await read(budget);
        }
        catch (MaxioCallException e)
        {
            _logger.LogWarning("Reconciliation read after {Operation} failed: {Kind} HTTP {Status}: {Detail}", operation, e.Kind, (int?)e.StatusCode, e.LogDetail);
            return default;
        }
    }

    private static SubscriptionBillingException OutcomeUnknown(string what, MaxioCallException e) =>
        new(503, "outcome_unknown",
            $"The billing provider did not confirm the {what} change and it could not be verified. Check your subscriptions before retrying.", e);

    private static decimal? ToAmount(long? cents) => cents is null ? null : decimal.Divide(cents.Value, 100m);

    private static string? JoinErrors(IReadOnlyList<string>? errors) =>
        errors is null || errors.Count == 0 ? null : string.Join(" ", errors.Where(e => !string.IsNullOrWhiteSpace(e)));

    private static string Clip(string? text) =>
        string.IsNullOrEmpty(text) ? "(empty body)" : text.Length <= 300 ? text : text[..300] + "…";

    /// <summary>A total deadline for one operation. Reads also stop when the caller disconnects; writes do not.</summary>
    private sealed class CallBudget : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly CancellationToken _caller;

        private CallBudget(TimeSpan limit, CancellationToken caller)
        {
            Limit = limit;
            _caller = caller;
            _cts = caller.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
            _cts.CancelAfter(limit);
        }

        public static CallBudget ForRead(CancellationToken caller) => new(TotalBudget, caller);
        public static CallBudget ForWrite() => new(TotalBudget, CancellationToken.None);
        public static CallBudget ForReconcile() => new(ReconcileBudget, CancellationToken.None);

        public TimeSpan Limit { get; }
        public CancellationToken Token => _cts.Token;

        /// <summary>True when the deadline (not the caller) cancelled the work.</summary>
        public bool Expired => _cts.IsCancellationRequested && !_caller.IsCancellationRequested;

        public void Dispose() => _cts.Dispose();
    }
}
