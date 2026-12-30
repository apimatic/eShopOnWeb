using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using M = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that fronts the Maxio SDK for subscription billing. Maxio is the system of record:
/// nothing about customers or subscriptions is stored locally, every answer is read from Maxio, and every
/// write is settled against Maxio's own record through <see cref="Converge"/>.
/// Every SDK failure leaves this class as a <see cref="BillingException"/>.
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Total budget for one API request's Maxio work (all calls, retries and backoff included).</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    internal const int CatalogPageSize = 200;   // the provider's maximum per_page
    internal const int CatalogMaxPages = 5;     // backstop: 1,000 plans
    private static readonly TimeSpan CatalogCacheTtl = TimeSpan.FromSeconds(60);

    // A subscription in one of these states counts as "held": subscribing to its plan again returns it.
    private static readonly HashSet<string> LiveStates = new(StringComparer.Ordinal)
    {
        SubscriptionState.Active.Value, SubscriptionState.Trialing.Value, SubscriptionState.Pending.Value,
        SubscriptionState.Assessing.Value, SubscriptionState.SoftFailure.Value, SubscriptionState.PastDue.Value,
        SubscriptionState.AwaitingSignup.Value,
    };

    // Maxio only migrates subscriptions in these states.
    private static readonly HashSet<string> MigratableStates = new(StringComparer.Ordinal)
    {
        SubscriptionState.Active.Value, SubscriptionState.Trialing.Value,
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly string _productFamilyHandle;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        Converge converge,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _cache = cache;
        _logger = logger;
        _productFamilyHandle = settings.Value.ProductFamilyHandle!.Trim();
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted)
    {
        using var budget = ReadBudget(requestAborted);
        return await Guard("ListProductsForProductFamily", () => GetCatalogAsync(budget.Token), budget.Token);
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionOutcome> SubscribeAsync(BillingCustomerIdentity shopper, string? planHandle, CancellationToken requestAborted)
    {
        var requested = RequireHandle(planHandle);

        // A write runs on its own budget, never on the caller's abort token: a hang-up must not cut a
        // write Maxio may already be carrying out (the retry then finds the record).
        using var budget = new CancellationTokenSource(CallBudget);
        var ct = budget.Token;

        var plan = await Guard("ListProductsForProductFamily", () => FindOfferedPlanAsync(requested, ct), ct)
                   ?? throw BillingException.BadRequest($"Plan {requested} is not offered by this store.");

        var customerId = await Guard("EnsureCustomer", () => EnsureCustomerAsync(shopper, ct), ct);

        var result = await Guard("CreateSubscription", () => _converge.Once(
            key: $"subscribe:{shopper.Reference}:{plan.Handle}",
            find: t => FindHeldSubscriptionAsync(customerId, plan.Handle, t),
            write: t => CreateSubscriptionAsync(customerId, plan.Handle, t),
            ct), ct);

        _logger.LogInformation("Subscribe {Reference} to {Plan}: subscription {SubscriptionId} ({State}), created={Created}",
            shopper.Reference, plan.Handle, result.Value.Id, result.Value.State?.Value, result.Created);

        return new SubscriptionOutcome(Map(result.Value), result.Created);
    }

    // ---------------------------------------------------------------- my subscriptions

    public async Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(BillingCustomerIdentity shopper, CancellationToken requestAborted)
    {
        using var budget = ReadBudget(requestAborted);
        var ct = budget.Token;

        // A read never creates a customer: no customer simply means no subscriptions yet.
        var customer = await Guard("ReadCustomerByReference", () => FindCustomerAsync(shopper.Reference, ct), ct);
        if (customer?.Id is not int customerId)
            return Array.Empty<CustomerSubscription>();

        var catalog = await Guard("ListProductsForProductFamily", () => GetCatalogAsync(ct), ct);
        var subscriptions = await Guard("ListCustomerSubscriptions", () => ListSubscriptionsAsync(customerId, ct), ct);

        return subscriptions
            .Where(s => IsInFamily(s, catalog))
            .OrderByDescending(s => s.Id)
            .Select(Map)
            .ToList();
    }

    // ---------------------------------------------------------------- switch plan

    public async Task<SubscriptionOutcome> SwitchPlanAsync(BillingCustomerIdentity shopper, int subscriptionId, string? newPlanHandle, CancellationToken requestAborted)
    {
        var requested = RequireHandle(newPlanHandle);

        using var budget = new CancellationTokenSource(CallBudget);
        var ct = budget.Token;

        var target = await Guard("ListProductsForProductFamily", () => FindOfferedPlanAsync(requested, ct), ct)
                     ?? throw BillingException.BadRequest($"Plan {requested} is not offered by this store.");

        await RequireOwnedSubscriptionAsync(shopper, subscriptionId, ct);

        M.Subscription? latest = null;
        var result = await Guard("MigrateSubscriptionProduct", () => _converge.Once(
            key: $"subscription:{subscriptionId}",
            find: async t =>
            {
                latest = await ReadSubscriptionAsync(subscriptionId, t);
                return HandleEquals(latest.Product?.Handle, target.Handle) ? latest : null;
            },
            write: async t =>
            {
                var state = latest?.State?.Value;
                if (state is null || !MigratableStates.Contains(state))
                    throw BillingException.Conflict($"Subscription {subscriptionId} is {state ?? "in an unknown state"} and cannot change plans.");

                var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new M.SubscriptionProductMigrationRequest
                        {
                            Migration = new M.SubscriptionProductMigration
                            {
                                ProductHandle = target.Handle,
                                // Keep the current billing period and prorate, rather than resetting the
                                // period and charging the new plan's full price today.
                                PreservePeriod = true,
                            },
                        },
                    },
                    cancellationToken: t);
                return response.Subscription ?? await ReadSubscriptionAsync(subscriptionId, t);
            },
            ct), ct);

        _logger.LogInformation("Switch {Reference} subscription {SubscriptionId} to {Plan}: changed={Changed}",
            shopper.Reference, subscriptionId, target.Handle, result.Created);

        return new SubscriptionOutcome(Map(result.Value), result.Created);
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionOutcome> CancelAsync(BillingCustomerIdentity shopper, int subscriptionId, CancellationToken requestAborted)
    {
        using var budget = new CancellationTokenSource(CallBudget);
        var ct = budget.Token;

        await RequireOwnedSubscriptionAsync(shopper, subscriptionId, ct);

        var result = await Guard("CancelSubscription", () => _converge.Once(
            key: $"subscription:{subscriptionId}",
            find: async t =>
            {
                var current = await ReadSubscriptionAsync(subscriptionId, t);
                return current.State?.Value == SubscriptionState.Canceled.Value ? current : null;
            },
            write: async t =>
            {
                // No schedule options: an immediate cancellation, so the subscription is no longer active afterwards.
                var response = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: t);
                return response.Subscription ?? await ReadSubscriptionAsync(subscriptionId, t);
            },
            ct), ct);

        _logger.LogInformation("Cancel {Reference} subscription {SubscriptionId}: changed={Changed}",
            shopper.Reference, subscriptionId, result.Created);

        return new SubscriptionOutcome(Map(result.Value), result.Created);
    }

    // ================================================================ Maxio reads/writes

    private async Task<PlanCatalog> GetCatalogAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue<PlanCatalog>(CatalogCacheKey, out var cached) && cached is not null)
            return cached;

        var plans = new List<SubscriptionPlan>();
        var complete = false;
        for (var page = 1; page <= CatalogMaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _productFamilyHandle,
                    Page = page,
                    PerPage = CatalogPageSize,
                },
                cancellationToken: ct);

            foreach (var item in items)
            {
                var product = item?.Product;
                if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                    continue;
                plans.Add(new SubscriptionPlan(
                    product.Handle!,
                    product.Name ?? product.Handle!,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < CatalogPageSize)
            {
                complete = true;
                break;
            }
        }

        if (!complete)
            _logger.LogWarning("Plan catalog for family {Family} hit the {MaxPages}-page cap; result is marked truncated", _productFamilyHandle, CatalogMaxPages);

        var catalog = new PlanCatalog(plans.OrderBy(p => p.PriceInCents ?? long.MaxValue).ThenBy(p => p.Handle).ToList(), Truncated: !complete);
        _cache.Set(CatalogCacheKey, catalog, CatalogCacheTtl);
        return catalog;
    }

    private string CatalogCacheKey => "maxio:catalog:" + _productFamilyHandle;

    /// <summary>The offered plan matching <paramref name="handle"/>, or null when this store does not offer it.</summary>
    private async Task<SubscriptionPlan?> FindOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var catalog = await GetCatalogAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => HandleEquals(p.Handle, handle));
        if (plan is null && catalog.Truncated)
        {
            // Fail closed, but tell the caller this is our limit, not their mistake.
            throw new BillingException(503, "The plan catalog is too large to validate this plan right now.");
        }
        return plan;
    }

    private async Task<int> EnsureCustomerAsync(BillingCustomerIdentity shopper, CancellationToken ct)
    {
        var result = await _converge.Once(
            key: "customer:" + shopper.Reference,
            find: t => FindCustomerAsync(shopper.Reference, t),
            write: async t =>
            {
                var response = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new M.CreateCustomerRequest
                        {
                            Customer = new M.CreateCustomer
                            {
                                FirstName = shopper.FirstName,
                                LastName = shopper.LastName,
                                Email = shopper.Email,
                                Reference = shopper.Reference, // unique per site: the customer's idempotency key
                            },
                        },
                    },
                    cancellationToken: t);
                return response.Customer;
            },
            ct);

        if (result.Created)
            _logger.LogInformation("Created Maxio customer {CustomerId} for {Reference}", result.Value.Id, shopper.Reference);

        return result.Value.Id ?? throw new BillingException(502, "The billing provider returned a customer without an id.");
    }

    /// <summary>The Maxio customer holding <paramref name="reference"/>, or null when Maxio says there is none.</summary>
    private async Task<M.Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);

            var customer = response.Customer;
            if (!string.Equals(customer.Reference, reference, StringComparison.OrdinalIgnoreCase))
            {
                // Never adopt a customer that does not carry our key.
                _logger.LogError("Maxio reference lookup for {Reference} returned customer {CustomerId} with a different reference", reference, customer.Id);
                throw new BillingException(502, "The billing provider returned an unexpected customer.");
            }
            return customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // the only status that means "no such customer"; anything else propagates
        }
    }

    private async Task<IReadOnlyList<M.Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var rows = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);

        return rows
            .Select(r => r?.Subscription)
            .Where(s => s?.Id is not null)
            .Select(s => s!)
            .ToList();
    }

    private async Task<M.Subscription?> FindHeldSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subscriptions = await ListSubscriptionsAsync(customerId, ct);
        return subscriptions
            .Where(s => HandleEquals(s.Product?.Handle, planHandle) && IsLive(s.State))
            .OrderByDescending(s => s.Id)
            .FirstOrDefault();
    }

    private async Task<M.Subscription> CreateSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var collectionMethod = await GetInvoiceCollectionMethodAsync(ct);
        var response = await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new M.CreateSubscriptionRequest
                {
                    Subscription = new M.CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        // This store captures no card: bill by invoice so signup never needs a payment method on file.
                        PaymentCollectionMethod = collectionMethod,
                    },
                },
            },
            cancellationToken: ct);

        return response.Subscription
               ?? await FindHeldSubscriptionAsync(customerId, planHandle, ct)
               ?? throw new BillingException(502, "The billing provider did not return the new subscription.");
    }

    /// <summary>
    /// The invoice-based collection method this site's architecture accepts: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on legacy statement-based sites. Read from the site once an hour.
    /// </summary>
    private async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        const string key = "maxio:site:invoice-collection-method";
        if (_cache.TryGetValue<CollectionMethod>(key, out var cached) && cached is not null)
            return cached;

        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var method = site.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
        _cache.Set(key, method, TimeSpan.FromHours(1));
        return method;
    }

    private async Task<M.Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct);
        return response.Subscription ?? throw new BillingException(502, "The billing provider returned an empty subscription.");
    }

    /// <summary>
    /// The subscription must belong to the caller (a subscription of the Maxio customer holding the caller's
    /// reference) and be on one of this store's plans; anything else is reported as not found.
    /// </summary>
    private async Task RequireOwnedSubscriptionAsync(BillingCustomerIdentity shopper, int subscriptionId, CancellationToken ct)
    {
        var notFound = BillingException.NotFound($"Subscription {subscriptionId} was not found.");

        var customer = await Guard("ReadCustomerByReference", () => FindCustomerAsync(shopper.Reference, ct), ct);
        if (customer?.Id is not int customerId)
            throw notFound;

        var subscriptions = await Guard("ListCustomerSubscriptions", () => ListSubscriptionsAsync(customerId, ct), ct);
        var owned = subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
        if (owned is null)
            throw notFound;

        var catalog = await Guard("ListProductsForProductFamily", () => GetCatalogAsync(ct), ct);
        if (!IsInFamily(owned, catalog))
            throw notFound;
    }

    // ================================================================ helpers

    private bool IsInFamily(M.Subscription subscription, PlanCatalog catalog)
    {
        var product = subscription.Product;
        if (product is null)
            return false;
        if (product.ProductFamily?.Handle is { } family)
            return HandleEquals(family, _productFamilyHandle);
        return catalog.Plans.Any(p => HandleEquals(p.Handle, product.Handle));
    }

    private static bool IsLive(SubscriptionState? state) => state?.Value is { } v && LiveStates.Contains(v);

    private static bool HandleEquals(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string RequireHandle(string? handle) =>
        string.IsNullOrWhiteSpace(handle) ? throw BillingException.BadRequest("planHandle is required.") : handle.Trim();

    private static CancellationTokenSource ReadBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    internal static CustomerSubscription Map(M.Subscription s)
    {
        var state = s.State?.Value ?? "unknown";
        return new CustomerSubscription(
            Id: s.Id ?? 0,
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents,
            Currency: s.Currency,
            State: state,
            IsActive: IsLive(s.State),
            NextBillingAt: IsLive(s.State) ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            CurrentPeriodEndsAt: s.CurrentPeriodEndsAt,
            ActivatedAt: s.ActivatedAt,
            CanceledAt: s.CanceledAt);
    }

    /// <summary>
    /// The one error boundary: every SDK failure (and our own budget running out) becomes a
    /// <see cref="BillingException"/> with a caller-safe message. The caller's own cancellation propagates.
    /// </summary>
    private async Task<T> Guard<T>(string operation, Func<Task<T>> call, CancellationToken budget)
    {
        try
        {
            return await call();
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested)
        {
            // Our budget ran out (on a read it is linked to the caller's abort, who is gone either way).
            _logger.LogWarning(ex, "Maxio {Operation} did not complete within the {Budget}s budget", operation, CallBudget.TotalSeconds);
            throw new BillingException(504, "The billing provider did not answer in time. Please retry; a repeated request is safe.", inner: ex);
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
    }

    private BillingException Translate(string operation, SdkException ex)
    {
        switch (ex)
        {
            case ApiException<CreateCustomerError> e:
                return FromStatus(operation, e, e.Error.Match(
                    onCustomerErrorResponseModel: m => CustomerErrors(m),
                    otherwise: _ => Array.Empty<string>()));
            case ApiException<CreateSubscriptionError> e:
                return FromStatus(operation, e, e.Error.Match(
                    onErrorListResponseModel: m => m.Errors,
                    otherwise: _ => Array.Empty<string>()));
            case ApiException<MigrateSubscriptionProductError> e:
                return FromStatus(operation, e, e.Error.Match(
                    onErrorListResponseModel: m => m.Errors,
                    otherwise: _ => Array.Empty<string>()));
            case ApiException<CancelSubscriptionError> e:
                return FromStatus(operation, e, e.Error.Match(
                    onCancelSubscriptionErrorResponse: u => u.Match(
                        onErrorListResponseModel: m => m.Errors,
                        onSingleErrorResponseModel: m => new[] { m.Error },
                        otherwise: _ => Array.Empty<string>()),
                    onNoContent: _ => Array.Empty<string>(),
                    otherwise: _ => Array.Empty<string>()));
            case ApiException<ListProductsForProductFamilyError> e:
                // The configured family is ours, so a 404 here is a deployment fault, not the caller's.
                _logger.LogError(e, "Maxio {Operation} failed with {Status}; check Maxio:ProductFamilyHandle", operation, (int)e.StatusCode);
                return new BillingException(502, "The plan catalog is unavailable.", inner: e);
            case ApiException<RawError> e:
                if ((int)e.StatusCode == 429 || (int)e.StatusCode >= 500)
                    _logger.LogWarning("Maxio {Operation} returned {Status}: {Body}", operation, (int)e.StatusCode, Truncate(e.Error.ReadAsString()));
                return FromStatus(operation, e, Array.Empty<string>());
            case ResponseDeserializationException e:
                _logger.LogError(e, "Maxio {Operation} returned {Status} with a body that did not match {TargetType}", operation, (int)e.StatusCode, e.TargetType.Name);
                return new BillingException(502, "The billing provider returned a response that could not be processed.", inner: e);
            case ApiException e:
                return FromStatus(operation, e, Array.Empty<string>());
            case SdkTimeoutException e:
                _logger.LogWarning(e, "Maxio {Operation} timed out after {Timeout}", operation, e.Timeout);
                return new BillingException(504, "The billing provider did not answer in time. Please retry; a repeated request is safe.", inner: e);
            case SdkConnectionException e:
                _logger.LogWarning(e, "Maxio {Operation} could not reach the provider", operation);
                return new BillingException(502, "The billing provider is unreachable. Please retry; a repeated request is safe.", inner: e);
            case AuthSchemeException e:
                _logger.LogError(e, "Maxio {Operation} has no usable credentials", operation);
                return new BillingException(500, "Billing is not configured correctly.", inner: e);
            default:
                _logger.LogError(ex, "Maxio {Operation} failed", operation);
                return new BillingException(502, "The billing provider request failed.", inner: ex);
        }
    }

    private BillingException FromStatus(string operation, ApiException e, IReadOnlyList<string> details)
    {
        var status = (int)e.StatusCode;
        switch (status)
        {
            case 401 or 403:
                _logger.LogError("Maxio {Operation} rejected our credentials ({Status}); check Maxio:ApiKey / Maxio:Subdomain", operation, status);
                return new BillingException(502, "The billing provider rejected this store's credentials.", inner: e);
            case 404:
                _logger.LogWarning("Maxio {Operation} returned 404", operation);
                return new BillingException(404, "The requested billing record was not found.", inner: e);
            case 422:
                _logger.LogWarning("Maxio {Operation} declined the request: {Details}", operation, string.Join(" | ", details));
                return new BillingException(422, "The billing provider declined the request.", details, e);
            case 429:
                return new BillingException(503, "The billing provider is busy. Please retry shortly.", inner: e);
            default:
                _logger.LogError("Maxio {Operation} failed with {Status}", operation, status);
                return new BillingException(502, "The billing provider request failed.", inner: e);
        }
    }

    private static IReadOnlyList<string> CustomerErrors(M.CustomerErrorResponseModel model) =>
        model.Errors is null
            ? Array.Empty<string>()
            : model.Errors.Match(
                onCustomerError: c => c.Customer is { } msg ? new[] { msg } : Array.Empty<string>(),
                onListOfString: l => l,
                otherwise: _ => Array.Empty<string>());

    private static string Truncate(string s) => s.Length <= 500 ? s : s[..500];
}
