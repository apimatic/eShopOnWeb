using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing (the system of record).
/// <list type="bullet">
/// <item>Every write is sent once (SDK retries off) on a fixed budget that ignores the caller hanging up.</item>
/// <item>Reads keep the SDK's retries and are bounded by a whole-call budget linked to the caller's token.</item>
/// <item>Subscribe, switch and cancel are idempotent: a read decides whether the request is already satisfied,
/// concurrent copies take turns per key, and a write whose outcome is unclear is settled by a read, never a resend.</item>
/// </list>
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>One shared retries-off options object passed to every write, so the SDK never resends one.</summary>
    internal static readonly RequestOptions WriteOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(45) };

    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(50);
    internal static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);

    public const int CatalogPageSize = 200;
    public const int CatalogMaxPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly KeyedTurns _turns;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly string _productFamilyHandle;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        KeyedTurns turns,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _turns = turns;
        _cache = cache;
        _logger = logger;
        _productFamilyHandle = settings.Value.ProductFamilyHandle?.Trim()
            ?? throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
    }

    // ------------------------------------------------------------------ plans

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var cacheKey = "maxio:plan-catalog:" + _productFamilyHandle;
        if (_cache.TryGetValue(cacheKey, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var catalog = await LoadCatalogAsync(cancellationToken);
        _cache.Set(cacheKey, catalog, CatalogCacheDuration);
        return catalog;
    }

    private async Task<PlanCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await ReadAsync("ListProductsForProductFamily", ct => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _productFamilyHandle,
                        Page = page,
                        PerPage = CatalogPageSize,
                    },
                    cancellationToken: ct), cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                // 404: the configured product family does not exist on this site — a deployment fault, not the caller's.
                _logger.LogError("Maxio ListProductsForProductFamily for family {ProductFamilyHandle} failed with HTTP {StatusCode}.",
                    _productFamilyHandle, (int)ex.StatusCode);
                throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                    "The subscription plan catalog is not available.", innerException: ex);
            }
            catch (SdkException ex)
            {
                throw Translate("ListProductsForProductFamily", ex);
            }

            foreach (var product in items.Select(i => i.Product))
            {
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents ?? 0,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < CatalogPageSize)
            {
                break;
            }

            if (page >= CatalogMaxPages)
            {
                truncated = true;
                _logger.LogWarning("Maxio plan catalog for family {ProductFamilyHandle} hit the {MaxPages}-page cap; the listing is truncated.",
                    _productFamilyHandle, CatalogMaxPages);
                break;
            }
        }

        return new PlanCatalog(plans, truncated);
    }

    /// <summary>The plan-handle invariant: a handle is accepted only if the family listing offers it.</summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var requested = planHandle?.Trim();
        if (string.IsNullOrEmpty(requested))
        {
            throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest, "A plan handle is required.");
        }

        var catalog = await GetPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, requested, StringComparison.OrdinalIgnoreCase));
        if (plan is not null)
        {
            return plan;
        }

        if (catalog.IsTruncated)
        {
            throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                "The plan catalog could not be read in full, so the requested plan cannot be validated right now.");
        }

        throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest,
            $"'{requested}' is not an available subscription plan.");
    }

    // ------------------------------------------------------------------ subscribe

    public async Task<SubscriptionChangeResult> SubscribeAsync(BillingCustomerIdentity customer, string planHandle, CancellationToken cancellationToken = default)
    {
        var reference = CustomerReference(customer);
        var plan = await RequireOfferedPlanAsync(planHandle, cancellationToken);

        return await _turns.TakeAsync("customer:" + reference, async () =>
        {
            var customerId = await EnsureCustomerAsync(reference, cancellationToken);

            // Repeat check: a live subscription to the requested plan is the answer to a repeated subscribe.
            var existing = FindLiveOnPlan(await ListSubscriptionsAsync(customerId, cancellationToken), plan.Handle);
            if (existing is not null)
            {
                _logger.LogInformation("Customer {CustomerId} already holds live subscription {SubscriptionId} on {PlanHandle}; nothing created.",
                    customerId, existing.Id, plan.Handle);
                return new SubscriptionChangeResult(existing, AlreadyInRequestedState: true);
            }

            var collectionMethod = await InvoiceCollectionMethodAsync(cancellationToken);

            try
            {
                var created = await WriteAsync("CreateSubscription", ct => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                // eShopOnWeb captures no cards: balances are invoiced rather than charged automatically.
                                PaymentCollectionMethod = collectionMethod,
                            },
                        },
                    },
                    requestOptions: WriteOnce,
                    cancellationToken: ct));

                var subscription = MapRequired(created.Subscription, "CreateSubscription");
                _logger.LogInformation("Created Maxio subscription {SubscriptionId} on {PlanHandle} for customer {CustomerId} (state {State}).",
                    subscription.Id, plan.Handle, customerId, subscription.State);
                return new SubscriptionChangeResult(subscription, AlreadyInRequestedState: false);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                // A refusal stands: it is never resent and no read turns it into a success.
                var reasons = ex.Error.Match(
                    onErrorListResponseModel: body => body.Errors,
                    otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());
                throw Refused("CreateSubscription", ex, reasons, "The subscription could not be created.");
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                _logger.LogWarning(ex, "Maxio CreateSubscription for customer {CustomerId} on {PlanHandle} had an unknown outcome; reconciling.",
                    customerId, plan.Handle);
                var landed = FindLiveOnPlan(await ListSubscriptionsAsync(customerId, CancellationToken.None), plan.Handle);
                if (landed is not null)
                {
                    return new SubscriptionChangeResult(landed, AlreadyInRequestedState: false);
                }

                throw OutcomeUnknown("CreateSubscription", ex,
                    "The subscription request was sent but its outcome could not be confirmed. Check your subscriptions before trying again.");
            }
            catch (SdkException ex)
            {
                throw Translate("CreateSubscription", ex);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Finds the caller's Maxio customer by reference, creating it once if absent. Maxio allows one customer
    /// per reference, so a create refused or cut off is settled by reading the reference again.
    /// </summary>
    private async Task<int> EnsureCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerIdAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing.Value;
        }

        try
        {
            var created = await WriteAsync("CreateCustomer", ct => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = FirstNameFor(reference),
                            LastName = "Customer",
                            Email = reference,
                            Reference = reference,
                        },
                    },
                },
                requestOptions: WriteOnce,
                cancellationToken: ct));

            var id = created.Customer.Id
                ?? throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "The billing provider returned an incomplete customer.");
            _logger.LogInformation("Created Maxio customer {CustomerId}.", id);
            return id;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            // 422 — typically "reference already taken" when a concurrent request won the race. Read once more.
            var raced = await FindCustomerIdAsync(reference, CancellationToken.None);
            if (raced is not null)
            {
                return raced.Value;
            }

            var reasons = ex.Error.Match(
                onCustomerErrorResponseModel: body => CustomerErrorReasons(body),
                otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());
            throw Refused("CreateCustomer", ex, reasons, "The billing account could not be created.");
        }
        catch (Exception ex) when (IsAmbiguous(ex))
        {
            _logger.LogWarning(ex, "Maxio CreateCustomer had an unknown outcome; reconciling by reference.");
            var landed = await FindCustomerIdAsync(reference, CancellationToken.None);
            if (landed is not null)
            {
                return landed.Value;
            }

            throw OutcomeUnknown("CreateCustomer", ex,
                "The billing account request was sent but its outcome could not be confirmed. Please try again shortly.");
        }
        catch (SdkException ex)
        {
            throw Translate("CreateCustomer", ex);
        }
    }

    // ------------------------------------------------------------------ list

    public async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(BillingCustomerIdentity customer, CancellationToken cancellationToken = default)
    {
        var customerId = await FindCustomerIdAsync(CustomerReference(customer), cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        return await ListSubscriptionsAsync(customerId.Value, cancellationToken);
    }

    // ------------------------------------------------------------------ switch

    public async Task<SubscriptionChangeResult> SwitchPlanAsync(BillingCustomerIdentity customer, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken = default)
    {
        var plan = await RequireOfferedPlanAsync(newPlanHandle, cancellationToken);

        return await _turns.TakeAsync("subscription:" + subscriptionId, async () =>
        {
            var current = await RequireOwnedSubscriptionAsync(customer, subscriptionId, cancellationToken);

            if (IsOnPlan(current, plan.Handle) && current.IsActive)
            {
                return new SubscriptionChangeResult(current, AlreadyInRequestedState: true);
            }

            if (!current.IsActive)
            {
                throw new SubscriptionBillingException(BillingFailureKind.Conflict,
                    $"Only an active subscription can switch plans; this subscription is '{current.State}'.");
            }

            try
            {
                var migrated = await WriteAsync("MigrateSubscriptionProduct", ct => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration
                            {
                                ProductHandle = plan.Handle,
                            },
                        },
                    },
                    requestOptions: WriteOnce,
                    cancellationToken: ct));

                var subscription = MapRequired(migrated.Subscription, "MigrateSubscriptionProduct");
                _logger.LogInformation("Migrated Maxio subscription {SubscriptionId} from {FromPlan} to {ToPlan}.",
                    subscriptionId, current.PlanHandle, plan.Handle);
                return new SubscriptionChangeResult(subscription, AlreadyInRequestedState: false);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex)
            {
                // A concurrent switch to the same plan is refused as "already on that product": read once more.
                var after = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                if (after is not null && IsOnPlan(after, plan.Handle) && after.IsActive)
                {
                    return new SubscriptionChangeResult(after, AlreadyInRequestedState: true);
                }

                var reasons = ex.Error.Match(
                    onErrorListResponseModel: body => body.Errors,
                    otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());
                throw Refused("MigrateSubscriptionProduct", ex, reasons, "The plan could not be switched.");
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                _logger.LogWarning(ex, "Maxio MigrateSubscriptionProduct for subscription {SubscriptionId} had an unknown outcome; reconciling.", subscriptionId);
                var after = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                if (after is not null && IsOnPlan(after, plan.Handle))
                {
                    return new SubscriptionChangeResult(after, AlreadyInRequestedState: false);
                }

                throw OutcomeUnknown("MigrateSubscriptionProduct", ex,
                    "The plan switch was sent but its outcome could not be confirmed. Check your subscriptions before trying again.");
            }
            catch (SdkException ex)
            {
                throw Translate("MigrateSubscriptionProduct", ex);
            }
        }, cancellationToken);
    }

    // ------------------------------------------------------------------ cancel

    public async Task<SubscriptionChangeResult> CancelAsync(BillingCustomerIdentity customer, int subscriptionId, CancellationToken cancellationToken = default)
    {
        return await _turns.TakeAsync("subscription:" + subscriptionId, async () =>
        {
            var current = await RequireOwnedSubscriptionAsync(customer, subscriptionId, cancellationToken);

            if (IsCanceled(current))
            {
                return new SubscriptionChangeResult(current, AlreadyInRequestedState: true);
            }

            try
            {
                // No body: cancel immediately.
                var canceled = await WriteAsync("CancelSubscription", ct => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    requestOptions: WriteOnce,
                    cancellationToken: ct));

                var subscription = MapRequired(canceled.Subscription, "CancelSubscription");
                _logger.LogInformation("Canceled Maxio subscription {SubscriptionId} (state {State}).", subscriptionId, subscription.State);
                return new SubscriptionChangeResult(subscription, AlreadyInRequestedState: false);
            }
            catch (ApiException<CancelSubscriptionError> ex)
            {
                var notFound = ex.Error.Match(
                    onCancelSubscriptionErrorResponse: _ => false,
                    onNoContent: _ => true,
                    otherwise: _ => false);
                if (notFound)
                {
                    throw new SubscriptionBillingException(BillingFailureKind.NotFound, "Subscription not found.", innerException: ex);
                }

                // 422, e.g. already canceled by a concurrent request: read once more.
                var after = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                if (after is not null && IsCanceled(after))
                {
                    return new SubscriptionChangeResult(after, AlreadyInRequestedState: true);
                }

                var reasons = ex.Error.Match(
                    onCancelSubscriptionErrorResponse: body => body.Match(
                        onErrorListResponseModel: list => list.Errors,
                        onSingleErrorResponseModel: single => (IReadOnlyList<string>)new[] { single.Error },
                        otherwise: _ => Array.Empty<string>()),
                    onNoContent: _ => Array.Empty<string>(),
                    otherwise: _ => Array.Empty<string>());
                throw Refused("CancelSubscription", ex, reasons, "The subscription could not be canceled.");
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                _logger.LogWarning(ex, "Maxio CancelSubscription for subscription {SubscriptionId} had an unknown outcome; reconciling.", subscriptionId);
                var after = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                if (after is not null && IsCanceled(after))
                {
                    return new SubscriptionChangeResult(after, AlreadyInRequestedState: false);
                }

                throw OutcomeUnknown("CancelSubscription", ex,
                    "The cancellation was sent but its outcome could not be confirmed. Check your subscriptions before trying again.");
            }
            catch (SdkException ex)
            {
                throw Translate("CancelSubscription", ex);
            }
        }, cancellationToken);
    }

    // ------------------------------------------------------------------ reads

    /// <summary>
    /// The non-automatic collection method valid for this site's architecture: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on statement-based ones. Never guessed when the site does not say.
    /// </summary>
    private async Task<CollectionMethod> InvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        const string cacheKey = "maxio:site:invoice-collection-method";
        if (_cache.TryGetValue(cacheKey, out CollectionMethod? cached) && cached is not null)
        {
            return cached;
        }

        bool? relationshipInvoicing;
        try
        {
            var site = await ReadAsync("ReadSite", ct => _client.Sites.ReadSite(cancellationToken: ct), cancellationToken);
            relationshipInvoicing = site.Site.RelationshipInvoicingEnabled;
            _logger.LogInformation("Maxio site relationship invoicing: {RelationshipInvoicing}; default collection method: {DefaultCollectionMethod}.",
                relationshipInvoicing, site.Site.DefaultPaymentCollectionMethod);
        }
        catch (SdkException ex)
        {
            throw Translate("ReadSite", ex);
        }

        if (relationshipInvoicing is null)
        {
            _logger.LogError("Maxio site did not report its invoicing architecture; cannot choose a payment collection method.");
            throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                "Subscriptions are temporarily unavailable: the billing site configuration could not be determined.");
        }

        var method = relationshipInvoicing.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        _cache.Set(cacheKey, method, SiteCacheDuration);
        return method;
    }

    /// <summary>The ownership invariant: the subscription must be one listed for the caller's own customer.</summary>
    private async Task<BillingSubscription> RequireOwnedSubscriptionAsync(BillingCustomerIdentity customer, int subscriptionId, CancellationToken cancellationToken)
    {
        var customerId = await FindCustomerIdAsync(CustomerReference(customer), cancellationToken);
        if (customerId is not null)
        {
            var owned = (await ListSubscriptionsAsync(customerId.Value, cancellationToken)).FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null)
            {
                return owned;
            }
        }

        // Same answer whether it does not exist or belongs to someone else.
        throw new SubscriptionBillingException(BillingFailureKind.NotFound, "Subscription not found.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await ReadAsync("ReadCustomerByReference", ct => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct), cancellationToken);

            if (response.Customer.Id is null || !string.Equals(response.Customer.Reference, reference, StringComparison.OrdinalIgnoreCase))
            {
                throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "The billing provider returned an unexpected customer.");
            }

            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate("ReadCustomerByReference", ex);
        }
    }

    private async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        try
        {
            var items = await ReadAsync("ListCustomerSubscriptions", ct => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct), cancellationToken);

            if (items.Count is 20 or 200)
            {
                // The endpoint is documented as returning all subscriptions; flag a possible silent server cap.
                _logger.LogWarning("Maxio ListCustomerSubscriptions returned exactly {Count} items for customer {CustomerId}; the list may be capped.",
                    items.Count, customerId);
            }

            return items
                .Select(i => i.Subscription)
                .Where(s => s?.Id is not null)
                .Select(s => Map(s!))
                .ToList();
        }
        catch (SdkException ex)
        {
            throw Translate("ListCustomerSubscriptions", ex);
        }
    }

    private async Task<BillingSubscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await ReadAsync("ReadSubscription", ct => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct), cancellationToken);
            return response.Subscription?.Id is null ? null : Map(response.Subscription);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate("ReadSubscription", ex);
        }
    }

    // ------------------------------------------------------------------ budgets

    /// <summary>A read: SDK retries on, bounded as a whole by <see cref="ReadBudget"/> and by the caller hanging up.</summary>
    private async Task<T> ReadAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken callerToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(ReadBudget);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = await call(cts.Token);
            _logger.LogDebug("Maxio {Operation} succeeded in {ElapsedMs} ms.", operation, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return result;
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Operation} exceeded the {Budget} read budget.", operation, ReadBudget);
            throw new SubscriptionBillingException(BillingFailureKind.ProviderTimeout,
                "The billing provider did not respond in time.", innerException: ex);
        }
    }

    /// <summary>
    /// A write: sent once (callers pass <see cref="WriteOnce"/>), bounded by <see cref="WriteBudget"/> only — the
    /// caller hanging up must not cut a write the provider may already be acting on.
    /// </summary>
    private async Task<T> WriteAsync<T>(string operation, Func<CancellationToken, Task<T>> call)
    {
        using var cts = new CancellationTokenSource(WriteBudget);
        var started = Stopwatch.GetTimestamp();
        var result = await call(cts.Token);
        _logger.LogInformation("Maxio {Operation} succeeded in {ElapsedMs} ms.", operation, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return result;
    }

    /// <summary>
    /// True when a write may have taken effect although we got no usable answer: no response (connection or
    /// timeout), our own budget ran out, or a 2xx body we could not read.
    /// </summary>
    private static bool IsAmbiguous(Exception ex) => ex switch
    {
        SdkConnectionException => true,          // includes SdkTimeoutException
        OperationCanceledException => true,      // writes run on the budget token only, so this is the budget
        ResponseDeserializationException rde => (int)rde.StatusCode is >= 200 and < 300,
        _ => false,
    };

    // ------------------------------------------------------------------ error translation

    private SubscriptionBillingException Refused(string operation, ApiException ex, IReadOnlyList<string> reasons, string message)
    {
        _logger.LogWarning("Maxio {Operation} refused with HTTP {StatusCode}: {Reasons}", operation, (int)ex.StatusCode, string.Join("; ", reasons));
        var status = (int)ex.StatusCode;
        if (status is 401 or 403 or 429 || status >= 500)
        {
            return new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "The billing provider is unavailable.", innerException: ex);
        }

        if (status == 404)
        {
            return new SubscriptionBillingException(BillingFailureKind.NotFound, "Not found.", innerException: ex);
        }

        return new SubscriptionBillingException(BillingFailureKind.Rejected, message, reasons, ex);
    }

    private SubscriptionBillingException OutcomeUnknown(string operation, Exception ex, string message)
    {
        _logger.LogError(ex, "Maxio {Operation} outcome unknown after reconciliation found no trace of it.", operation);
        return new SubscriptionBillingException(BillingFailureKind.OutcomeUnknown, message, innerException: ex);
    }

    /// <summary>The shared ladder for SDK failures not handled by an operation's own typed catch.</summary>
    private SubscriptionBillingException Translate(string operation, SdkException ex)
    {
        switch (ex)
        {
            case ApiException<RawError> raw:
                return Refused(operation, raw, Array.Empty<string>(), "The billing provider rejected the request.");

            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio {Operation} returned an unreadable body (HTTP {StatusCode}, expected {TargetType}).",
                    operation, (int)rde.StatusCode, rde.TargetType.Name);
                return (int)rde.StatusCode is >= 400 and < 500 and not (401 or 403 or 429)
                    ? new SubscriptionBillingException(BillingFailureKind.Rejected, "The billing provider rejected the request.", innerException: rde)
                    : new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "The billing provider returned a response that could not be processed.", innerException: rde);

            case ApiException api:
                return Refused(operation, api, Array.Empty<string>(), "The billing provider rejected the request.");

            case SdkTimeoutException timeout:
                _logger.LogError(timeout, "Maxio {Operation} timed out after {Timeout}.", operation, timeout.Timeout);
                return new SubscriptionBillingException(BillingFailureKind.ProviderTimeout, "The billing provider did not respond in time.", innerException: timeout);

            case SdkConnectionException connection:
                _logger.LogError(connection, "Maxio {Operation} could not reach the provider.", operation);
                return new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "The billing provider is unreachable.", innerException: connection);

            case AuthSchemeException auth:
                _logger.LogError(auth.InnerException ?? auth, "Maxio {Operation} could not authenticate: credentials missing or unusable.", operation);
                return new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "The billing provider is unavailable.", innerException: auth);

            default:
                _logger.LogError(ex, "Maxio {Operation} failed.", operation);
                return new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "The billing provider is unavailable.", innerException: ex);
        }
    }

    private static IReadOnlyList<string> CustomerErrorReasons(CustomerErrorResponseModel body)
    {
        if (body.Errors is null)
        {
            return Array.Empty<string>();
        }

        return body.Errors.Match(
            onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer) ? Array.Empty<string>() : new[] { e.Customer! },
            onListOfString: list => list,
            otherwise: _ => Array.Empty<string>());
    }

    // ------------------------------------------------------------------ mapping

    /// <summary>The Maxio customer reference for an eShopOnWeb user: the normalized user name (unique in Identity).</summary>
    internal static string CustomerReference(BillingCustomerIdentity customer)
    {
        if (string.IsNullOrWhiteSpace(customer.UserName))
        {
            throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest, "The caller's identity is missing.");
        }

        return customer.UserName.Trim().ToLowerInvariant();
    }

    private static string FirstNameFor(string reference)
    {
        var at = reference.IndexOf('@');
        var local = at > 0 ? reference[..at] : reference;
        return string.IsNullOrWhiteSpace(local) ? "eShop" : local;
    }

    private static BillingSubscription? FindLiveOnPlan(IEnumerable<BillingSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => s.IsActive && IsOnPlan(s, planHandle));

    private static bool IsOnPlan(BillingSubscription subscription, string planHandle) =>
        string.Equals(subscription.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase);

    private static bool IsCanceled(BillingSubscription subscription) =>
        subscription.State == SubscriptionState.Canceled.Value;

    private static BillingSubscription MapRequired(Subscription? subscription, string operation) =>
        subscription?.Id is null
            ? throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                $"The billing provider returned an incomplete subscription ({operation}).")
            : Map(subscription);

    internal static BillingSubscription Map(Subscription s)
    {
        var state = s.State;
        var isActive = state is not null && (state == SubscriptionState.Active || state == SubscriptionState.Trialing);
        var isCanceled = state is not null && state == SubscriptionState.Canceled;

        return new BillingSubscription(
            Id: s.Id!.Value,
            State: state?.Value ?? "unknown",
            IsActive: isActive,
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents,
            Currency: s.Currency,
            Interval: s.Product?.Interval,
            IntervalUnit: s.Product?.IntervalUnit?.Value,
            NextBillingAt: isCanceled ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CanceledAt: s.CanceledAt);
    }
}
