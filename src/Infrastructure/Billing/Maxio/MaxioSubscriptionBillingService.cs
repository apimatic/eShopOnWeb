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
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// The one class that fronts the Maxio Advanced Billing SDK. It owns:
/// <list type="bullet">
/// <item>the total time budget of every public call (one linked token passed to every SDK call);</item>
/// <item>the claim → SDK call → record order for both writes (duplicate prevention);</item>
/// <item>settling writes whose outcome is unknown by re-reading Maxio by the reference that was sent;</item>
/// <item>translating every SDK failure into a caller-safe <see cref="SubscriptionBillingException"/>.</item>
/// </list>
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Total budget for the Maxio work of one public call.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    /// <summary>Budget for re-reading Maxio after a write whose outcome is unknown (on a fresh token).</summary>
    public static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);

    /// <summary>A Pending claim older than this is considered abandoned (process died mid-call) and may be taken over.</summary>
    public static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromMinutes(2);

    /// <summary>How long a duplicate request waits for the in-flight one before answering 409.</summary>
    public static readonly TimeSpan ClaimWait = TimeSpan.FromSeconds(8);

    public const int PageSize = 200;   // the list operations' documented maximum per_page
    public const int MaxPages = 5;

    private static readonly TimeSpan PlanCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimPollInterval = TimeSpan.FromMilliseconds(250);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingClaimStore _claims;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        BillingClaimStore claims,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        TimeProvider clock,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _cache = cache;
        _settings = settings.Value;
        _clock = clock;
        _logger = logger;
    }

    private string ProductFamilyHandle => _settings.ProductFamilyHandle!.Trim();

    // ------------------------------------------------------------------ references

    /// <summary>
    /// Stable, deterministic Maxio customer reference for an eShopOnWeb user. Derived from the token's user name
    /// (the Identity user id is regenerated on every in-memory reseed, so it is not stable). Hashed so no email
    /// address appears in references, URLs or logs.
    /// </summary>
    public static string CustomerReference(string userName)
    {
        var normalized = userName.Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>One subscription per user per plan: the subscription reference is customer reference + plan handle.</summary>
    public static string SubscriptionReference(string customerReference, string planHandle) =>
        customerReference + "-" + planHandle;

    private static string CustomerClaimKey(string customerReference) => "customer:" + customerReference;
    private static string SubscriptionClaimKey(string subscriptionReference) => "subscription:" + subscriptionReference;

    // ------------------------------------------------------------------ GET /api/subscription-plans

    public async Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        using var budget = CreateBudget(cancellationToken);
        try
        {
            return await GetPlansAsync(forceRefresh: false, budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw BudgetExceeded();
        }
    }

    private async Task<SubscriptionPlanCatalog> GetPlansAsync(bool forceRefresh, CancellationToken token)
    {
        var cacheKey = "maxio-plans:" + ProductFamilyHandle;
        if (!forceRefresh && _cache.TryGetValue(cacheKey, out SubscriptionPlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var catalog = await ReadPlansAsync(token);
        _cache.Set(cacheKey, catalog, PlanCacheTtl);
        return catalog;
    }

    /// <summary>Paged read of the configured family's products, capped at <see cref="MaxPages"/>.</summary>
    private async Task<SubscriptionPlanCatalog> ReadPlansAsync(CancellationToken token)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + ProductFamilyHandle,
                        Page = page,
                        PerPage = PageSize,
                    },
                    cancellationToken: token);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: message =>
                    {
                        // 404: the configured product family does not exist on this site — our configuration.
                        _logger.LogError("Maxio product family {ProductFamilyHandle} not found ({StatusCode}): {ProviderMessage}",
                            ProductFamilyHandle, (int)ex.StatusCode, Truncate(message));
                        return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                            "The subscription plan catalog is not available.", ex);
                    },
                    otherwise: raw => TranslateRaw(ex, raw, "ListProductsForProductFamily"));
            }
            catch (SdkException ex)
            {
                throw Translate(ex, "ListProductsForProductFamily");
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

            if (items.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                truncated = true;
                _logger.LogWarning("Maxio plan list for {ProductFamilyHandle} stopped at the {MaxPages}-page cap; result is partial",
                    ProductFamilyHandle, MaxPages);
            }
        }

        return new SubscriptionPlanCatalog(plans, truncated);
    }

    // ------------------------------------------------------------------ POST /api/subscriptions

    public async Task<SubscribeResult> SubscribeAsync(SubscriberProfile subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(subscriber.UserName))
        {
            throw new SubscriptionBillingException(SubscriptionBillingFailure.InvalidRequest, "The caller has no user identity.");
        }
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException(SubscriptionBillingFailure.InvalidRequest, "A plan handle is required.");
        }

        planHandle = planHandle.Trim();
        using var budget = CreateBudget(cancellationToken);
        try
        {
            // Invariant: the plan must be one this application offers (a non-archived product of the configured
            // family, as returned by ListProductsForProductFamily). Checked before any claim or write.
            var plan = await FindOfferedPlanAsync(planHandle, budget.Token)
                ?? throw new SubscriptionBillingException(SubscriptionBillingFailure.InvalidRequest,
                    "Unknown plan. Choose a plan handle returned by GET /api/subscription-plans.");

            var customerReference = CustomerReference(subscriber.UserName);
            var customerId = await EnsureCustomerAsync(subscriber, customerReference, budget.Token);
            return await EnsureSubscriptionAsync(customerReference, customerId, plan.Handle, budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw BudgetExceeded();
        }
    }

    private async Task<SubscriptionPlan?> FindOfferedPlanAsync(string planHandle, CancellationToken token)
    {
        var catalog = await GetPlansAsync(forceRefresh: false, token);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        // Not in the cached catalog: re-read once so a plan added in the last minute is not refused.
        catalog = await GetPlansAsync(forceRefresh: true, token);
        return catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
    }

    /// <summary>Ensures exactly one Maxio customer exists for the shopper; returns its Maxio id.</summary>
    private async Task<int> EnsureCustomerAsync(SubscriberProfile subscriber, string customerReference, CancellationToken token)
    {
        var claim = await AcquireClaimAsync(CustomerClaimKey(customerReference), token);
        var claimRecorded = false;
        try
        {
            // Find first: covers a claim lost on restart, a previous Unknown outcome, and re-validates a Completed one.
            var existing = await ReadCustomerByReferenceAsync(customerReference, token);
            if (existing?.Id is int existingId)
            {
                await _claims.CompleteAsync(claim, existingId);
                claimRecorded = true;
                _logger.LogInformation("Reusing Maxio customer {MaxioCustomerId} for reference {CustomerReference}", existingId, customerReference);
                return existingId;
            }

            var (firstName, lastName) = CustomerNames(subscriber);
            CustomerResponse created;
            try
            {
                created = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = firstName,
                                LastName = lastName,
                                Email = subscriber.Email,
                                Reference = customerReference,
                            },
                        },
                    },
                    cancellationToken: token);
            }
            catch (ApiException<CreateCustomerError> ex)
            {
                var messages = ex.Error.Match(
                    onCustomerErrorResponse1: body => CustomerErrorMessages(body),
                    otherwise: raw => new[] { $"HTTP {(int)raw.StatusCode}" });
                _logger.LogWarning("Maxio CreateCustomer rejected ({StatusCode}) for reference {CustomerReference}: {ProviderErrors}",
                    (int)ex.StatusCode, customerReference, Truncate(string.Join("; ", messages)));

                // A customer with this reference may have been created by a request whose claim was lost.
                var raced = await SettleCustomerAsync(customerReference);
                if (raced is int racedId)
                {
                    await _claims.CompleteAsync(claim, racedId);
                    claimRecorded = true;
                    return racedId;
                }

                await _claims.ReleaseAsync(claim, deleteClaim: true);
                claimRecorded = true;
                throw RejectedOrUnavailable(ex, messages, "CreateCustomer");
            }
            catch (Exception ex) when (IsAmbiguousWriteFailure(ex))
            {
                _logger.LogWarning(ex, "Maxio CreateCustomer outcome unknown for reference {CustomerReference}; re-reading", customerReference);
                var settled = await SettleCustomerAsync(customerReference);
                if (settled is int settledId)
                {
                    await _claims.CompleteAsync(claim, settledId);
                    claimRecorded = true;
                    _logger.LogInformation("Settled Maxio customer {MaxioCustomerId} for reference {CustomerReference}", settledId, customerReference);
                    token.ThrowIfCancellationRequested();
                    return settledId;
                }

                await _claims.MarkUnknownAsync(claim);
                claimRecorded = true;
                _logger.LogError("Maxio CreateCustomer for reference {CustomerReference} left Unknown; the next request settles it", customerReference);
                throw OutcomeUnknown(ex);
            }

            var customerId = created.Customer?.Id;
            if (customerId is not int id)
            {
                // A success without an id: we cannot tell what was created. Settle by reference.
                var settled = await SettleCustomerAsync(customerReference);
                if (settled is not int settledId)
                {
                    await _claims.MarkUnknownAsync(claim);
                    claimRecorded = true;
                    throw OutcomeUnknown(null);
                }
                id = settledId;
            }

            await _claims.CompleteAsync(claim, id);
            claimRecorded = true;
            _logger.LogInformation("Created Maxio customer {MaxioCustomerId} for reference {CustomerReference}", id, customerReference);
            return id;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "EnsureCustomer");
        }
        finally
        {
            if (!claimRecorded)
            {
                // Nothing was written (a read failed, or the caller/budget cancelled before the write):
                // give the claim back, restoring any earlier Completed/Unknown state.
                await _claims.ReleaseAsync(claim, deleteClaim: false);
            }
        }
    }

    /// <summary>Ensures the customer is enrolled in the plan exactly once; returns the subscription.</summary>
    private async Task<SubscribeResult> EnsureSubscriptionAsync(string customerReference, int customerId, string planHandle, CancellationToken token)
    {
        var subscriptionReference = SubscriptionReference(customerReference, planHandle);
        var claim = await AcquireClaimAsync(SubscriptionClaimKey(subscriptionReference), token);
        var claimRecorded = false;
        try
        {
            var existing = await FindSubscriptionAsync(subscriptionReference, token);
            if (existing?.Id is int existingId)
            {
                await _claims.CompleteAsync(claim, existingId);
                claimRecorded = true;
                _logger.LogInformation("Subscription {MaxioSubscriptionId} already exists for reference {SubscriptionReference}", existingId, subscriptionReference);
                return new SubscribeResult(Map(existing), Created: false);
            }

            var collectionMethod = await ResolveCollectionMethodAsync(token);

            SubscriptionResponse response;
            try
            {
                response = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                Reference = subscriptionReference,
                                PaymentCollectionMethod = collectionMethod,
                            },
                        },
                    },
                    cancellationToken: token);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                var messages = ex.Error.Match(
                    onErrorListResponse1: body => body.Errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToArray(),
                    otherwise: raw => new[] { $"HTTP {(int)raw.StatusCode}" });
                _logger.LogWarning("Maxio CreateSubscription rejected ({StatusCode}) for reference {SubscriptionReference}: {ProviderErrors}",
                    (int)ex.StatusCode, subscriptionReference, Truncate(string.Join("; ", messages)));

                var raced = await SettleSubscriptionAsync(subscriptionReference);
                if (raced?.Id is int racedId)
                {
                    await _claims.CompleteAsync(claim, racedId);
                    claimRecorded = true;
                    return new SubscribeResult(Map(raced), Created: false);
                }

                await _claims.ReleaseAsync(claim, deleteClaim: true);
                claimRecorded = true;
                throw RejectedOrUnavailable(ex, messages, "CreateSubscription");
            }
            catch (Exception ex) when (IsAmbiguousWriteFailure(ex))
            {
                _logger.LogWarning(ex, "Maxio CreateSubscription outcome unknown for reference {SubscriptionReference}; re-reading", subscriptionReference);
                var settled = await SettleSubscriptionAsync(subscriptionReference);
                if (settled?.Id is int settledId)
                {
                    await _claims.CompleteAsync(claim, settledId);
                    claimRecorded = true;
                    _logger.LogInformation("Settled subscription {MaxioSubscriptionId} for reference {SubscriptionReference}", settledId, subscriptionReference);
                    return new SubscribeResult(Map(settled), Created: true);
                }

                await _claims.MarkUnknownAsync(claim);
                claimRecorded = true;
                _logger.LogError("Maxio CreateSubscription for reference {SubscriptionReference} left Unknown; the next request settles it", subscriptionReference);
                throw OutcomeUnknown(ex);
            }

            var subscription = response.Subscription;
            if (subscription?.Id is not int subscriptionId)
            {
                subscription = await SettleSubscriptionAsync(subscriptionReference);
                if (subscription?.Id is not int settledId)
                {
                    await _claims.MarkUnknownAsync(claim);
                    claimRecorded = true;
                    throw OutcomeUnknown(null);
                }
                subscriptionId = settledId;
            }

            await _claims.CompleteAsync(claim, subscriptionId);
            claimRecorded = true;
            _logger.LogInformation("Created subscription {MaxioSubscriptionId} on plan {PlanHandle} for Maxio customer {MaxioCustomerId}",
                subscriptionId, planHandle, customerId);
            return new SubscribeResult(Map(subscription), Created: true);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "EnsureSubscription");
        }
        finally
        {
            if (!claimRecorded)
            {
                await _claims.ReleaseAsync(claim, deleteClaim: false);
            }
        }
    }

    // ------------------------------------------------------------------ GET /api/my-subscriptions

    public async Task<CustomerSubscriptionList> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionBillingException(SubscriptionBillingFailure.InvalidRequest, "The caller has no user identity.");
        }

        var customerReference = CustomerReference(userName);
        using var budget = CreateBudget(cancellationToken);
        try
        {
            // The caller's customer id comes only from the reference derived from their own token.
            var customer = await ReadCustomerByReferenceAsync(customerReference, budget.Token);
            if (customer?.Id is not int customerId)
            {
                return new CustomerSubscriptionList(Array.Empty<CustomerSubscription>(), Truncated: false);
            }

            var result = await ReadSubscriptionsAsync(customerId, budget.Token);
            await SettleUnknownSubscriptionClaimsAsync(customerReference, result.Subscriptions);
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw BudgetExceeded();
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "ListSubscriptions");
        }
    }

    /// <summary>Paged read of one customer's subscriptions, capped at <see cref="MaxPages"/>.</summary>
    private async Task<CustomerSubscriptionList> ReadSubscriptionsAsync(int customerId, CancellationToken token)
    {
        var subscriptions = new List<CustomerSubscription>();
        var truncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<SubscriptionResponse> items;
            try
            {
                items = await _client.Subscriptions.ListSubscriptions(
                    new ListSubscriptionsRequest
                    {
                        CustomerId = customerId,
                        Page = page,
                        PerPage = PageSize,
                    },
                    cancellationToken: token);
            }
            catch (ApiException<RawError> ex)
            {
                throw TranslateRaw(ex, ex.Error, "ListSubscriptions");
            }

            subscriptions.AddRange(items
                .Select(i => i.Subscription)
                .Where(s => s?.Id is not null)
                .Select(s => Map(s!)));

            if (items.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                truncated = true;
                _logger.LogWarning("Maxio subscription list for customer {MaxioCustomerId} stopped at the {MaxPages}-page cap; result is partial",
                    customerId, MaxPages);
            }
        }

        return new CustomerSubscriptionList(subscriptions, truncated);
    }

    /// <summary>Unknown subscription outcomes that the list now shows as landed are recorded as Completed.</summary>
    private async Task SettleUnknownSubscriptionClaimsAsync(string customerReference, IReadOnlyList<CustomerSubscription> subscriptions)
    {
        var claims = await _claims.ListByPrefixAsync(SubscriptionClaimKey(customerReference + "-"), CancellationToken.None);
        foreach (var claim in claims.Where(c => c.State == BillingClaimState.Unknown))
        {
            var reference = claim.Key.Substring("subscription:".Length);
            var landed = subscriptions.FirstOrDefault(s => string.Equals(s.Reference, reference, StringComparison.Ordinal));
            if (landed is not null)
            {
                await _claims.SettleUnknownAsync(claim.Key, landed.Id);
                _logger.LogInformation("Settled Unknown subscription claim {SubscriptionReference} as {MaxioSubscriptionId}", reference, landed.Id);
            }
        }
    }

    // ------------------------------------------------------------------ SDK reads used by the flows

    /// <summary>
    /// This integration captures no payment method (no card form, no 3-DS), and Maxio refuses a paid product under
    /// automatic collection without one (business rule createSubscription.19). Subscriptions are therefore
    /// invoiced: the collection method valid for the site's architecture (createSubscription.1/.40) —
    /// <c>remittance</c> on Relationship Invoicing sites, <c>invoice</c> on legacy statement-based sites — read
    /// from the site itself so the same build works on any site. Cached: a site's architecture does not flip.
    /// </summary>
    private async Task<MaxioAdvancedBilling.Models.Enums.CollectionMethod> ResolveCollectionMethodAsync(CancellationToken token)
    {
        const string cacheKey = "maxio-site-collection-method";
        if (_cache.TryGetValue(cacheKey, out MaxioAdvancedBilling.Models.Enums.CollectionMethod? cached) && cached is not null)
        {
            return cached;
        }

        SiteResponse site;
        try
        {
            site = await _client.Sites.ReadSite(cancellationToken: token);
        }
        catch (ApiException<RawError> ex)
        {
            throw TranslateRaw(ex, ex.Error, "ReadSite");
        }

        var method = site.Site.RelationshipInvoicingEnabled == false
            ? MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice
            : MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance;
        _logger.LogInformation("Maxio site relationship invoicing = {RelationshipInvoicing}; subscriptions use {CollectionMethod} collection",
            site.Site.RelationshipInvoicingEnabled, method.Value);
        _cache.Set(cacheKey, method, TimeSpan.FromHours(1));
        return method;
    }

    /// <summary>Customer by reference, or null when Maxio has none (404).</summary>
    private async Task<Customer?> ReadCustomerByReferenceAsync(string customerReference, CancellationToken token)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = customerReference },
                cancellationToken: token);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw TranslateRaw(ex, ex.Error, "ReadCustomerByReference");
        }
    }

    /// <summary>Subscription by reference, or null when Maxio has none (404).</summary>
    private async Task<Subscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken token)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = subscriptionReference },
                cancellationToken: token);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            return ex.Error.Match<Subscription?>(
                onNoContent: _ => null,
                otherwise: raw => throw TranslateRaw(ex, raw, "FindSubscription"));
        }
    }

    /// <summary>
    /// Re-reads the customer by reference on a fresh token (the request's own may be the one that fired).
    /// Returns the id, or null when it is not found or the re-read itself fails — the outcome is then still unknown.
    /// </summary>
    private async Task<int?> SettleCustomerAsync(string customerReference)
    {
        using var settle = new CancellationTokenSource(SettleBudget);
        try
        {
            return (await ReadCustomerByReferenceAsync(customerReference, settle.Token))?.Id;
        }
        catch (Exception ex) when (ex is SdkException or SubscriptionBillingException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Re-reading Maxio customer {CustomerReference} failed", customerReference);
            return null;
        }
    }

    private async Task<Subscription?> SettleSubscriptionAsync(string subscriptionReference)
    {
        using var settle = new CancellationTokenSource(SettleBudget);
        try
        {
            return await FindSubscriptionAsync(subscriptionReference, settle.Token);
        }
        catch (Exception ex) when (ex is SdkException or SubscriptionBillingException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Re-reading Maxio subscription {SubscriptionReference} failed", subscriptionReference);
            return null;
        }
    }

    // ------------------------------------------------------------------ claims

    /// <summary>
    /// Takes the claim, waiting briefly while another request holds it (a double-click). When the other request
    /// finishes, its Completed claim is taken over and re-validated against Maxio, so both clicks get the same
    /// subscription; if it is still busy after <see cref="ClaimWait"/>, the caller gets 409.
    /// </summary>
    private async Task<BillingClaimHandle> AcquireClaimAsync(string key, CancellationToken token)
    {
        var deadline = _clock.GetUtcNow() + ClaimWait;
        while (true)
        {
            try
            {
                return await _claims.AcquireAsync(key, ClaimStaleAfter, token);
            }
            catch (BillingClaimBusyException) when (_clock.GetUtcNow() < deadline)
            {
                await Task.Delay(ClaimPollInterval, _clock, token);
            }
            catch (BillingClaimBusyException)
            {
                _logger.LogInformation("Billing claim {ClaimKey} is still held by another request", key);
                throw new SubscriptionBillingException(SubscriptionBillingFailure.InProgress,
                    "This subscription request is already being processed. Retry shortly; retrying is safe.")
                {
                    RetryAfterSeconds = 2,
                };
            }
        }
    }

    // ------------------------------------------------------------------ mapping

    private static CustomerSubscription Map(Subscription subscription) => new(
        subscription.Id ?? 0,
        subscription.Reference,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents,
        subscription.Currency,
        subscription.State?.Value ?? "unknown",
        subscription.PaymentCollectionMethod?.Value,
        // Next billing date: the next assessment, else the end of the current period. Offsets are preserved.
        subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        subscription.CurrentPeriodEndsAt,
        subscription.CreatedAt);

    private static (string FirstName, string LastName) CustomerNames(SubscriberProfile subscriber)
    {
        var first = subscriber.FirstName?.Trim();
        var last = subscriber.LastName?.Trim();
        if (string.IsNullOrEmpty(first))
        {
            var at = subscriber.Email.IndexOf('@');
            first = at > 0 ? subscriber.Email[..at] : subscriber.UserName.Trim();
        }
        if (string.IsNullOrEmpty(last))
        {
            last = "Shopper";
        }
        return (first, last);
    }

    private static string[] CustomerErrorMessages(CustomerErrorResponse1 body)
    {
        if (body.Errors is null)
        {
            return Array.Empty<string>();
        }

        return body.Errors.Match(
            onCustomerError: error => string.IsNullOrWhiteSpace(error.Customer) ? Array.Empty<string>() : new[] { error.Customer },
            onListOfString: list => list.Where(e => !string.IsNullOrWhiteSpace(e)).ToArray(),
            otherwise: raw => new[] { raw.ToString() });
    }

    // ------------------------------------------------------------------ budget & error translation

    private static CancellationTokenSource CreateBudget(CancellationToken callerToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(RequestBudget);
        return budget;
    }

    /// <summary>
    /// A write failure after which the write may still have landed: no usable response (connection/timeout),
    /// a cancellation while it was in flight, or a success body we could not read.
    /// </summary>
    private static bool IsAmbiguousWriteFailure(Exception ex) => ex switch
    {
        SdkConnectionException => true,            // includes SdkTimeoutException
        OperationCanceledException => true,        // budget fired or the caller went away mid-write
        ResponseDeserializationException rde => (int)rde.StatusCode is >= 200 and < 300,
        _ => false,
    };

    private SubscriptionBillingException BudgetExceeded()
    {
        _logger.LogWarning("Maxio call exceeded the {Budget} request budget", RequestBudget);
        return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
            "The billing provider did not respond in time. Please retry.")
        {
            RetryAfterSeconds = 5,
        };
    }

    private static SubscriptionBillingException OutcomeUnknown(Exception? inner) =>
        new(SubscriptionBillingFailure.OutcomeUnknown,
            "We could not confirm the subscription with the billing provider yet. Retry shortly; retrying is safe and will not create a duplicate.",
            inner)
        {
            RetryAfterSeconds = 5,
        };

    private SubscriptionBillingException RejectedOrUnavailable(ApiException ex, IReadOnlyCollection<string> messages, string operation)
    {
        var status = (int)ex.StatusCode;
        if (status is 401 or 403 or 429 || status >= 500)
        {
            return Translate(ex, operation);
        }

        var detail = messages.Count == 0 ? "The billing provider rejected the request." : Truncate(string.Join(" ", messages));
        return new SubscriptionBillingException(SubscriptionBillingFailure.Rejected, detail, ex);
    }

    private SubscriptionBillingException TranslateRaw(ApiException ex, RawError raw, string operation)
    {
        _logger.LogWarning("Maxio {Operation} failed with {StatusCode}: {ProviderBody}", operation, (int)ex.StatusCode, Truncate(SafeRead(raw)));
        return Translate(ex, operation, alreadyLogged: true);
    }

    /// <summary>The one mapping from SDK failure kind to caller-facing failure, used by every call site.</summary>
    private SubscriptionBillingException Translate(SdkException ex, string operation, bool alreadyLogged = false)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio {Operation} returned an unreadable {StatusCode} body for {TargetType}", operation, (int)rde.StatusCode, rde.TargetType.Name);
                return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                    "The billing provider returned a response that could not be processed.", ex);

            case ApiException api:
                var status = (int)api.StatusCode;
                if (!alreadyLogged)
                {
                    _logger.LogWarning(api, "Maxio {Operation} failed with {StatusCode}", operation, status);
                }
                if (status is 401 or 403)
                {
                    _logger.LogError("Maxio rejected our credentials ({StatusCode}) on {Operation}; check Maxio:ApiKey / Maxio:Subdomain", status, operation);
                    return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable, "The billing provider is unavailable.", ex);
                }
                if (status == 429)
                {
                    return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                        "The billing provider is busy. Please retry shortly.", ex) { RetryAfterSeconds = 10 };
                }
                return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                    "The billing provider could not complete the request.", ex);

            case SdkTimeoutException timeout:
                _logger.LogWarning(timeout, "Maxio {Operation} timed out after {Timeout}", operation, timeout.Timeout);
                return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                    "The billing provider did not respond in time. Please retry.", ex) { RetryAfterSeconds = 5 };

            case SdkConnectionException:
                _logger.LogWarning(ex, "Maxio {Operation} could not reach the provider", operation);
                return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                    "The billing provider is unreachable. Please retry.", ex) { RetryAfterSeconds = 5 };

            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or could not be applied on {Operation}", operation);
                return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable, "The billing provider is unavailable.", ex);

            default:
                _logger.LogError(ex, "Maxio {Operation} failed", operation);
                return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable, "The billing provider is unavailable.", ex);
        }
    }

    private static string SafeRead(RawError raw)
    {
        try
        {
            return raw.ReadAsString();
        }
        catch (Exception)
        {
            return "<unreadable body>";
        }
    }

    private static string Truncate(string? value, int max = 500) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= max ? value : value[..max] + "…";
}
