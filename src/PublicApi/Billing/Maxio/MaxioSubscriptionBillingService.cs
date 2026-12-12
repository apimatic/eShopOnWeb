using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioModels = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// Subscription billing with Maxio Advanced Billing as the system of record. Nothing is stored
/// locally: the eShop user maps to a Maxio customer through a deterministic customer reference,
/// and each (user, plan) maps to a subscription through a deterministic subscription reference,
/// so repeats, races and restarts are all settled by looking the provider's record up.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Provider maximum for <c>per_page</c> on the product list.</summary>
    internal const int PlanPageSize = 200;

    /// <summary>Page cap for the catalog walk (2,000 plans) — a bound that does not trust the provider to stop.</summary>
    internal const int MaxPlanPages = 10;

    /// <summary>
    /// The customer-subscriptions list takes no paging input; a reply this long may be a first page
    /// only (UNVERIFIED provider default), so the result is flagged as possibly truncated.
    /// </summary>
    internal const int ProviderDefaultPageSize = 20;

    /// <summary>Whole-call budget for a read endpoint (also bounded by the caller hanging up).</summary>
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whole-call budget for the subscribe writes (find + create customer + find + create subscription).
    /// Not linked to the caller: a hang-up must not cut a write the provider may already be carrying out.
    /// </summary>
    internal static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan PlanCacheDuration = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly string _productFamilyHandle;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        Converge converge,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _cache = cache;
        _logger = logger;
        _productFamilyHandle = settings.Value.ProductFamilyHandle!.Trim();
    }

    public Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        RunAsync(ReadBudget, cancellationToken, linkCaller: true, async ct =>
        {
            if (_cache.TryGetValue(PlanCacheKey, out SubscriptionPlanCatalog? cached) && cached is not null)
            {
                return cached;
            }

            return await FetchPlansAsync(ct);
        });

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken)
    {
        // Cross-operation invariant: the handle must be one the plan list offers, checked before any write.
        var (plan, collectionMethod) = await RunAsync(ReadBudget, cancellationToken, linkCaller: true,
            async ct => (await EnsurePlanOfferedAsync(planHandle.Trim(), ct), await ResolveCollectionMethodAsync(ct)));

        var customerReference = CustomerReference(subscriber.UserName);
        var subscriptionReference = SubscriptionReference(customerReference, plan.Handle);

        return await RunAsync(WriteBudget, cancellationToken, linkCaller: false, async ct =>
        {
            var (customer, customerCreated) = await _converge.Once(
                customerReference,
                t => FindCustomerAsync(customerReference, t),
                t => CreateCustomerAsync(subscriber, customerReference, t),
                ex => LogReconcile("CreateCustomer", customerReference, ex),
                ct);

            var (subscription, created) = await _converge.Once(
                subscriptionReference,
                t => FindSubscriptionAsync(subscriptionReference, customerReference, t),
                t => CreateSubscriptionAsync(plan.Handle, customerReference, subscriptionReference, collectionMethod, t),
                ex => LogReconcile("CreateSubscription", subscriptionReference, ex),
                ct);

            _logger.LogInformation(
                "Subscribe {Outcome}: customer {CustomerReference} (Maxio id {CustomerId}, {CustomerOutcome}), subscription {SubscriptionId} on {PlanHandle}, state {State}",
                created ? "created" : "already existed", customerReference, customer.Id,
                customerCreated ? "created" : "existing", subscription.Id, plan.Handle, subscription.State?.Value);

            return new SubscribeResult(Map(subscription), created);
        });
    }

    public Task<SubscriptionList> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken) =>
        RunAsync(ReadBudget, cancellationToken, linkCaller: true, async ct =>
        {
            var customerReference = CustomerReference(userName);

            // A read never creates: a user with no Maxio customer simply has no subscriptions.
            var customer = await FindCustomerAsync(customerReference, ct);
            if (customer is null)
            {
                return new SubscriptionList(Array.Empty<SubscriptionDetails>(), PossiblyTruncated: false);
            }

            if (customer.Id is not int customerId)
            {
                throw new BillingException(BillingErrorKind.Unavailable, "The billing provider returned a customer without an id.");
            }

            var items = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);

            var subscriptions = items
                .Select(item => item?.Subscription)
                .Where(s => s is not null)
                .Select(s => Map(s!))
                .ToList();

            return new SubscriptionList(subscriptions, PossiblyTruncated: items.Count >= ProviderDefaultPageSize);
        });

    // ---- Keys -------------------------------------------------------------------------------

    /// <summary>
    /// Stable, non-reversible customer reference for an eShop user name (Identity user names are
    /// case-insensitive, so they are normalized the way Identity does). Does not expose the e-mail.
    /// </summary>
    public static string CustomerReference(string userName)
    {
        var normalized = userName.Trim().ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>The subscription key: the user and the plan they asked for.</summary>
    public static string SubscriptionReference(string customerReference, string planHandle) =>
        $"{customerReference}-{planHandle}";

    // ---- Plans ------------------------------------------------------------------------------

    private string PlanCacheKey => "maxio:plans:" + _productFamilyHandle;

    private async Task<SubscriptionPlanCatalog> FetchPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages)
            {
                truncated = true;
                _logger.LogWarning("Plan catalog {ProductFamily} exceeds {MaxPages} pages of {PageSize}; returning a truncated list",
                    _productFamilyHandle, MaxPlanPages, PlanPageSize);
                break;
            }

            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _productFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                },
                cancellationToken: ct);

            foreach (var product in items.Select(i => i?.Product))
            {
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < PlanPageSize)
            {
                break;
            }
        }

        var catalog = new SubscriptionPlanCatalog(plans, truncated);
        _cache.Set(PlanCacheKey, catalog, PlanCacheDuration);
        return catalog;
    }

    private async Task<SubscriptionPlan> EnsurePlanOfferedAsync(string planHandle, CancellationToken ct)
    {
        if (_cache.TryGetValue(PlanCacheKey, out SubscriptionPlanCatalog? cached) && cached is not null
            && Find(cached, planHandle) is { } cachedPlan)
        {
            return cachedPlan;
        }

        // Not in a (possibly stale) cached set: re-read the offered set before refusing.
        var fresh = await FetchPlansAsync(ct);
        if (Find(fresh, planHandle) is { } plan)
        {
            return plan;
        }

        if (fresh.Truncated)
        {
            throw new BillingException(BillingErrorKind.Unavailable,
                "The plan could not be verified because the plan catalog is larger than this shop can read.");
        }

        throw new BillingException(BillingErrorKind.InvalidRequest, $"'{planHandle}' is not a plan offered by this shop.");

        // Handles are compared exactly, as the provider does.
        static SubscriptionPlan? Find(SubscriptionPlanCatalog catalog, string handle) =>
            catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
    }

    // ---- Payment collection -------------------------------------------------------------------

    private const string CollectionMethodCacheKey = "maxio:collection-method";
    private static readonly TimeSpan CollectionMethodCacheDuration = TimeSpan.FromHours(1);

    /// <summary>
    /// The invoice-based collection method this site accepts: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on legacy Statements sites. Read from the site, not configured,
    /// so the same build works on any site. Cached; a failed read is not.
    /// </summary>
    private async Task<MaxioModels.Enums.CollectionMethod> ResolveCollectionMethodAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(CollectionMethodCacheKey, out MaxioModels.Enums.CollectionMethod? cached) && cached is not null)
        {
            return cached;
        }

        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var method = site.RelationshipInvoicingEnabled switch
        {
            true => MaxioModels.Enums.CollectionMethod.Remittance,
            false => MaxioModels.Enums.CollectionMethod.Invoice,
            null => null,
        };

        if (method is null)
        {
            _logger.LogError("Maxio site {Subdomain} did not report its invoicing architecture; cannot choose a payment collection method",
                site.Subdomain);
            throw new BillingException(BillingErrorKind.Unavailable, "Subscriptions are not available: the billing site configuration could not be determined.");
        }

        _logger.LogInformation("Maxio site {Subdomain} (test: {IsTest}, relationship invoicing: {RelationshipInvoicing}, site default {SiteDefault}) — subscriptions use {CollectionMethod} collection",
            site.Subdomain, site.Test, site.RelationshipInvoicingEnabled, site.DefaultPaymentCollectionMethod, method.Value);
        _cache.Set(CollectionMethodCacheKey, method, CollectionMethodCacheDuration);
        return method;
    }

    // ---- Customer ---------------------------------------------------------------------------

    private async Task<MaxioModels.Customer?> FindCustomerAsync(string customerReference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = customerReference },
                cancellationToken: ct);

            var customer = response.Customer;
            return customer is not null && string.Equals(customer.Reference, customerReference, StringComparison.Ordinal)
                ? customer
                : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<MaxioModels.Customer> CreateCustomerAsync(Subscriber subscriber, string customerReference, CancellationToken ct)
    {
        var email = subscriber.Email.Trim();
        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : email;

        var response = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new MaxioModels.CreateCustomerRequest
                {
                    Customer = new MaxioModels.CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = "eShopOnWeb",
                        Email = email,
                        Reference = customerReference,
                    },
                },
            },
            cancellationToken: ct);

        _logger.LogInformation("Created Maxio customer {CustomerId} for reference {CustomerReference}",
            response.Customer.Id, customerReference);
        return response.Customer;
    }

    // ---- Subscription -----------------------------------------------------------------------

    private async Task<MaxioModels.Subscription?> FindSubscriptionAsync(string subscriptionReference, string customerReference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = subscriptionReference },
                cancellationToken: ct);

            var subscription = response.Subscription;
            if (subscription is null || !string.Equals(subscription.Reference, subscriptionReference, StringComparison.Ordinal))
            {
                return null;
            }

            // A match carries the key we sent AND belongs to this user's customer.
            if (subscription.Customer is { } owner && !string.Equals(owner.Reference, customerReference, StringComparison.Ordinal))
            {
                _logger.LogWarning("Subscription reference {SubscriptionReference} belongs to another customer; not treated as a match",
                    subscriptionReference);
                return null;
            }

            return subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _) || ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<MaxioModels.Subscription> CreateSubscriptionAsync(string planHandle, string customerReference,
        string subscriptionReference, MaxioModels.Enums.CollectionMethod collectionMethod, CancellationToken ct)
    {
        var response = await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new MaxioModels.CreateSubscriptionRequest
                {
                    Subscription = new MaxioModels.CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerReference = customerReference,
                        Reference = subscriptionReference,
                        // Invoice-based collection: no card is captured, so the customer pays invoices
                        // (createSubscription.40). Value valid for this site's architecture (createSubscription.1/.6).
                        PaymentCollectionMethod = collectionMethod,
                    },
                },
            },
            cancellationToken: ct);

        if (response.Subscription is { } created)
        {
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} ({SubscriptionReference}) on {PlanHandle}",
                created.Id, subscriptionReference, planHandle);
            return created;
        }

        // A 2xx without the record: read it back by its key rather than guess.
        return await FindSubscriptionAsync(subscriptionReference, customerReference, ct)
            ?? throw new BillingException(BillingErrorKind.Unavailable,
                "The billing provider accepted the subscription but did not return it. Retrying the request is safe.");
    }

    private static SubscriptionDetails Map(MaxioModels.Subscription s) => new(
        s.Id,
        s.Reference,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit?.Value,
        s.State?.Value,
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CreatedAt);

    // ---- Call boundary: budget + one error ladder --------------------------------------------

    /// <summary>
    /// Runs <paramref name="body"/> under a whole-call budget and converts every SDK failure into a
    /// <see cref="BillingException"/> with a caller-safe message. The caller's own cancellation
    /// (hang-up) passes through untouched.
    /// </summary>
    private async Task<T> RunAsync<T>(TimeSpan budget, CancellationToken callerToken, bool linkCaller,
        Func<CancellationToken, Task<T>> body)
    {
        using var cts = linkCaller
            ? CancellationTokenSource.CreateLinkedTokenSource(callerToken)
            : new CancellationTokenSource();
        cts.CancelAfter(budget);

        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (linkCaller && callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not BillingException && Translate(ex, budget) is { } translated)
        {
            throw translated;
        }
    }

    private BillingException? Translate(Exception ex, TimeSpan budget)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e:
                return FromStatus(e, e.Error.Match(
                    onErrorListResponse1: body => body.Errors,
                    otherwise: _ => Array.Empty<string>()));

            case ApiException<CreateCustomerError> e:
                return FromStatus(e, e.Error.Match(
                    onCustomerErrorResponse1: body => body.Errors?.Match(
                        onCustomerError: c => c.Customer is { } message ? new[] { message } : Array.Empty<string>(),
                        onListOfString: list => list,
                        otherwise: _ => Array.Empty<string>()) ?? Array.Empty<string>(),
                    otherwise: _ => Array.Empty<string>()));

            case ApiException<ListProductsForProductFamilyError> e when e.Error.TryGetString(out _) || e.StatusCode == HttpStatusCode.NotFound:
                // The configured product family does not exist on this site: our configuration, not the caller's fault.
                _logger.LogError(e, "Maxio product family {ProductFamily} was not found (HTTP {Status}); check Maxio:ProductFamilyHandle. {ProviderRequestIds}",
                    _productFamilyHandle, (int)e.StatusCode, ProviderRequestIds(e));
                return new BillingException(BillingErrorKind.Unavailable, "The subscription catalog is not available.", e);

            case ApiException<ListProductsForProductFamilyError> e:
                return FromStatus(e, Array.Empty<string>());

            case ApiException<FindSubscriptionError> e:
                return FromStatus(e, Array.Empty<string>());

            case ApiException<RawError> e:
                return FromStatus(e, Array.Empty<string>());

            case ResponseDeserializationException e:
                // 2xx: the outcome is unknown; non-2xx: the provider refused and only the detail was lost.
                _logger.LogError(e, "Maxio returned an unreadable {TargetType} body (HTTP {Status}). {ProviderRequestIds}",
                    e.TargetType.Name, (int)e.StatusCode, ProviderRequestIds(e));
                return new BillingException(BillingErrorKind.Unavailable, "The billing provider returned a response that could not be processed.", e);

            case ApiException e:
                return FromStatus(e, Array.Empty<string>());

            case SdkTimeoutException e:
                _logger.LogWarning(e, "Maxio did not answer within {Timeout}", e.Timeout);
                return new BillingException(BillingErrorKind.Timeout, "The billing provider did not answer in time. Retrying the request is safe.", e);

            case SdkConnectionException e:
                _logger.LogWarning(e, "Maxio could not be reached");
                return new BillingException(BillingErrorKind.Unavailable, "The billing provider could not be reached. Retrying the request is safe.", e);

            case AuthSchemeException e:
                _logger.LogError(e, "Maxio credentials are missing or could not be applied");
                return new BillingException(BillingErrorKind.Unavailable, "The billing provider is not available.", e);

            case OperationCanceledException e:
                _logger.LogWarning(e, "Maxio call exceeded its {Budget} budget", budget);
                return new BillingException(BillingErrorKind.Timeout, "The billing provider did not answer in time. Retrying the request is safe.", e);

            default:
                return null; // not an SDK failure: let it surface as the bug it is
        }
    }

    private BillingException FromStatus(ApiException e, IReadOnlyList<string> providerErrors)
    {
        var status = (int)e.StatusCode;
        var requestIds = ProviderRequestIds(e);

        switch (status)
        {
            case 401 or 403:
                // Our credentials, not the caller's: never tell the shopper they are unauthenticated.
                _logger.LogError(e, "Maxio rejected the configured credentials (HTTP {Status}); check Maxio:ApiKey / Maxio:Subdomain. {ProviderRequestIds}",
                    status, requestIds);
                return new BillingException(BillingErrorKind.Unavailable, "The billing provider is not available.", e);

            case 429:
                _logger.LogWarning(e, "Maxio rate limit reached (HTTP 429). {ProviderRequestIds}", requestIds);
                return new BillingException(BillingErrorKind.RateLimited, "The billing provider is busy. Please try again shortly.", e);

            case 422:
                _logger.LogWarning(e, "Maxio refused the request (HTTP 422): {ProviderErrors}. {ProviderRequestIds}",
                    string.Join("; ", providerErrors), requestIds);
                return new BillingException(BillingErrorKind.Rejected,
                    providerErrors.Count > 0 ? "The billing provider refused the request: " + string.Join("; ", providerErrors)
                                             : "The billing provider refused the request.",
                    e, providerErrors);

            default:
                // Other 4xx: a request this integration built, not something the shopper can fix. 5xx: provider fault.
                _logger.LogError(e, "Maxio call failed (HTTP {Status}): {ProviderErrors}. {ProviderRequestIds}",
                    status, string.Join("; ", providerErrors), requestIds);
                return new BillingException(BillingErrorKind.Unavailable, "The billing provider could not complete the request.", e);
        }
    }

    private void LogReconcile(string operation, string key, Exception ex) =>
        _logger.LogWarning(ex, "{Operation} for {Key} failed or its outcome is unknown ({Failure}); re-reading the provider's record",
            operation, key, ex is ApiException api ? $"HTTP {(int)api.StatusCode}" : ex.GetType().Name);

    /// <summary>Request-correlation headers the provider sent, if any (names vary; values are not secret).</summary>
    private static string ProviderRequestIds(ApiException e) =>
        string.Join(", ", e.Headers
            .Where(h => h.Key.Contains("request-id", StringComparison.OrdinalIgnoreCase)
                        || h.Key.Contains("correlation", StringComparison.OrdinalIgnoreCase))
            .Select(h => $"{h.Key}={string.Join("|", h.Value)}"));
}
