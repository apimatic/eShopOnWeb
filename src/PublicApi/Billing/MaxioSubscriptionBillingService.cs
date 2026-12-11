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
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that fronts the Maxio Advanced Billing SDK. Every SDK call runs under a single whole-operation
/// budget, every SDK failure is translated into a <see cref="BillingException"/> here, and every write is guarded
/// by a durable claim (<see cref="IBillingClaimStore"/>) taken <b>before</b> Maxio is called.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Total time one public operation may spend talking to Maxio (all calls, retries and backoff).</summary>
    internal static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(30);

    /// <summary>Budget for the re-read that settles a write whose outcome is unknown.</summary>
    internal static readonly TimeSpan ReconciliationBudget = TimeSpan.FromSeconds(10);

    /// <summary>A claim left in <see cref="BillingClaimState.Claimed"/> longer than this was abandoned and may be taken over.</summary>
    internal static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);

    internal const int PlanPageSize = 200;   // the operation's documented maximum
    internal const int MaxPlanPages = 5;
    internal static readonly TimeSpan PlanCacheDuration = TimeSpan.FromSeconds(60);
    private const string PlanCacheKey = "maxio:subscription-plans";

    /// <summary>The site's billing architecture is account configuration: re-read it at most this often.</summary>
    internal static readonly TimeSpan SiteArchitectureCacheDuration = TimeSpan.FromHours(1);
    private const string CollectionMethodCacheKey = "maxio:site-collection-method";

    /// <summary>Writes are sent exactly once by the SDK; the claim + reference re-read own every retry.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly IBillingClaimStore _claims;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient maxio,
        IBillingClaimStore claims,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _maxio = maxio;
        _claims = claims;
        _cache = cache;
        _settings = settings.Value;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        return await GuardAsync(() => GetPlansCoreAsync(budget.Token), cancellationToken);
    }

    private async Task<SubscriptionPlanCatalog> GetPlansCoreAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(PlanCacheKey, out SubscriptionPlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var catalog = await LoadPlansAsync(ct);
        _cache.Set(PlanCacheKey, catalog, PlanCacheDuration);
        return catalog;
    }

    private async Task<SubscriptionPlanCatalog> LoadPlansAsync(CancellationToken ct)
    {
        var familyId = "handle:" + _settings.ProductFamilyHandle!.Trim();
        var plans = new List<SubscriptionPlan>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _maxio.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = PlanPageSize,
                    },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: _ => ProviderError(ex, "list plans", "The configured subscription product family was not found at the billing provider."),
                    otherwise: _ => FromStatus(ex, "list plans"));
            }

            foreach (var product in items.Select(i => i.Product))
            {
                if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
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

            if (items.Count < PlanPageSize)
            {
                break;
            }

            if (page >= MaxPlanPages)
            {
                // The last page read was full: there may be more. The caller is told the list is partial.
                truncated = true;
                _logger.LogWarning("Plan list for product family {ProductFamily} truncated after {Pages} pages", familyId, page);
                break;
            }
        }

        return new SubscriptionPlanCatalog(plans, truncated);
    }

    // ------------------------------------------------------------------ subscribe

    public async Task<SubscriptionEnrollment> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailureKind.InvalidRequest, "planHandle is required.");
        }

        // Deliberately NOT linked to the HTTP request's abort token: once a write has been claimed it is seen through
        // (within the budget) even if the shopper's connection drops, so its outcome is always recorded.
        using var budget = new CancellationTokenSource(OperationBudget);
        return await GuardAsync(() => SubscribeCoreAsync(subscriber, planHandle.Trim(), budget.Token), CancellationToken.None);
    }

    private async Task<SubscriptionEnrollment> SubscribeCoreAsync(Subscriber subscriber, string planHandle, CancellationToken ct)
    {
        // Cross-operation invariant: the handle must be one of the plans this application offers.
        var catalog = await GetPlansCoreAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new BillingException(BillingFailureKind.InvalidRequest, catalog.Truncated
                ? $"Plan '{planHandle}' is not among the plans that could be read; it cannot be subscribed to."
                : $"Plan '{planHandle}' is not an available subscription plan.");
        }

        // Resolved before any claim is taken: a failure here leaves nothing to release.
        var collectionMethod = await GetCollectionMethodAsync(ct);

        var userKey = UserKey(subscriber.UserName);
        var customerId = await EnsureCustomerAsync(subscriber, userKey, ct);
        return await EnsureSubscriptionAsync(userKey, customerId, plan, collectionMethod, ct, allowStaleClaimRetry: true);
    }

    /// <summary>
    /// eShop does not capture cards, so subscriptions are invoiced instead of charged automatically. The valid
    /// non-automatic collection method depends on the site's billing architecture: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on statement-based sites. An unknown architecture fails closed.
    /// </summary>
    private async Task<CollectionMethod> GetCollectionMethodAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(CollectionMethodCacheKey, out CollectionMethod? cached) && cached is not null)
        {
            return cached;
        }

        SiteResponse site;
        try
        {
            site = await _maxio.Sites.ReadSite(cancellationToken: ct);
        }
        catch (ApiException<RawError> ex)
        {
            throw FromStatus(ex, "read site");
        }

        CollectionMethod method = site.Site.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            null => throw UnknownSiteArchitecture(),
        };

        _cache.Set(CollectionMethodCacheKey, method, SiteArchitectureCacheDuration);
        return method;
    }

    private BillingException UnknownSiteArchitecture()
    {
        _logger.LogError("Maxio site did not report relationship_invoicing_enabled; cannot choose a payment collection method");
        return new BillingException(BillingFailureKind.ProviderError, "The billing provider's site configuration could not be determined.");
    }

    private async Task<int> EnsureCustomerAsync(Subscriber subscriber, string userKey, CancellationToken ct)
    {
        var reference = CustomerReference(userKey);
        var acquisition = await _claims.TryAcquireAsync(CustomerClaimKey(userKey), userKey, BillingClaimKinds.Customer, reference, ClaimLease, ct);
        switch (acquisition.Status)
        {
            case ClaimAcquisitionStatus.AlreadyCompleted when acquisition.Claim.ExternalId is int knownId:
                return knownId;
            case ClaimAcquisitionStatus.InProgress:
                throw new BillingException(BillingFailureKind.Conflict, "Your billing account is being set up by another request. Try again in a moment.");
        }

        var claim = acquisition.Claim;
        var confirmedAbsent = false;
        try
        {
            // Adopt a customer that already exists for this reference (earlier run, or an unknown outcome).
            var existing = await FindCustomerIdAsync(reference, ct);
            if (existing is int existingId)
            {
                await _claims.CompleteAsync(claim, existingId, CancellationToken.None);
                return existingId;
            }

            confirmedAbsent = true;
            return await CreateCustomerAsync(claim, subscriber, reference, ct);
        }
        catch (Exception ex) when (ex is not BillingException { Kind: BillingFailureKind.OutcomePending })
        {
            await AbandonClaimAsync(acquisition, confirmedAbsent, ex);
            throw;
        }
    }

    private async Task<int> CreateCustomerAsync(BillingClaim claim, Subscriber subscriber, string reference, CancellationToken ct)
    {
        var (firstName, lastName) = NamesFor(subscriber);
        CustomerResponse response;
        try
        {
            response = await _maxio.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = subscriber.Email,
                            Reference = reference,
                        },
                    },
                },
                SendOnce,
                ct);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = ex.Error.Match(
                onCustomerErrorResponse1: body => DescribeCustomerErrors(body),
                otherwise: _ => null);
            _logger.LogWarning("Maxio refused to create customer {Reference}: HTTP {Status} {Detail}", reference, (int)ex.StatusCode, detail);
            throw ProviderError(ex, "create customer", "The billing provider refused to create a billing account for this user.");
        }
        catch (Exception ex) when (IsUnknownOutcome(ex, ct))
        {
            // The request may have reached Maxio before the failure: settle by re-reading, never report "failed".
            return await SettleCustomerAsync(claim, reference, ex);
        }

        if (response.Customer.Id is not int id)
        {
            return await SettleCustomerAsync(claim, reference, null);
        }

        await _claims.CompleteAsync(claim, id, CancellationToken.None);
        _logger.LogInformation("Created Maxio customer {CustomerId} for reference {Reference}", id, reference);
        return id;
    }

    private async Task<int> SettleCustomerAsync(BillingClaim claim, string reference, Exception? cause)
    {
        _logger.LogWarning(cause, "Outcome of Maxio customer create for {Reference} is unknown; re-reading by reference", reference);
        using var reconcile = new CancellationTokenSource(ReconciliationBudget);
        int? found;
        try
        {
            found = await FindCustomerIdAsync(reference, reconcile.Token);
        }
        catch (Exception ex) when (ex is BillingException or SdkException or OperationCanceledException)
        {
            // The re-read failed too: the outcome stays unknown. Keep the claim (as Unknown) so no duplicate can be
            // created; the user's next request settles it.
            await MarkUnknownAsync(claim, ex);
            throw OutcomePending();
        }

        if (found is int id)
        {
            await _claims.CompleteAsync(claim, id, CancellationToken.None);
            _logger.LogInformation("Settled Maxio customer {CustomerId} for reference {Reference}", id, reference);
            return id;
        }

        await ReleaseQuietlyAsync(claim);
        throw new BillingException(BillingFailureKind.Unavailable, "The billing provider could not be reached; nothing was created. Please try again.", innerException: cause);
    }

    private async Task<SubscriptionEnrollment> EnsureSubscriptionAsync(string userKey, int customerId, SubscriptionPlan plan, CollectionMethod collectionMethod, CancellationToken ct, bool allowStaleClaimRetry)
    {
        var reference = SubscriptionReference(userKey, plan.Handle);
        var acquisition = await _claims.TryAcquireAsync(SubscriptionClaimKey(userKey, plan.Handle), userKey, BillingClaimKinds.Subscription, reference, ClaimLease, ct);

        if (acquisition.Status == ClaimAcquisitionStatus.InProgress)
        {
            throw new BillingException(BillingFailureKind.Conflict, $"A subscription to '{plan.Handle}' is already being created for you. Try again in a moment.");
        }

        if (acquisition.Status == ClaimAcquisitionStatus.AlreadyCompleted)
        {
            // Idempotent replay: return the subscription that already exists for this user and plan.
            var current = await FindSubscriptionAsync(reference, ct);
            if (current is not null)
            {
                return new SubscriptionEnrollment(ToSummary(current), Created: false);
            }

            // Our record says completed but Maxio has no such subscription any more: drop the stale record, retry once.
            await ReleaseQuietlyAsync(acquisition.Claim);
            if (!allowStaleClaimRetry)
            {
                throw new BillingException(BillingFailureKind.Conflict, "Your subscription state changed during the request. Please try again.");
            }

            return await EnsureSubscriptionAsync(userKey, customerId, plan, collectionMethod, ct, allowStaleClaimRetry: false);
        }

        var claim = acquisition.Claim;
        var confirmedAbsent = false;
        try
        {
            // Adopt a subscription that already exists for this reference (earlier run, or an unknown outcome).
            var existing = await FindSubscriptionAsync(reference, ct);
            if (existing?.Id is int existingId)
            {
                await _claims.CompleteAsync(claim, existingId, CancellationToken.None);
                return new SubscriptionEnrollment(ToSummary(existing), Created: false);
            }

            confirmedAbsent = true;
            return await CreateSubscriptionAsync(claim, customerId, plan, collectionMethod, reference, ct);
        }
        catch (Exception ex) when (ex is not BillingException { Kind: BillingFailureKind.OutcomePending })
        {
            await AbandonClaimAsync(acquisition, confirmedAbsent, ex);
            throw;
        }
    }

    private async Task<SubscriptionEnrollment> CreateSubscriptionAsync(BillingClaim claim, int customerId, SubscriptionPlan plan, CollectionMethod collectionMethod, string reference, CancellationToken ct)
    {
        SubscriptionResponse response;
        try
        {
            response = await _maxio.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                SendOnce,
                ct);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var reasons = ex.Error.Match(
                onErrorListResponse1: body => (IReadOnlyList<string>)body.Errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToList(),
                otherwise: _ => Array.Empty<string>());
            _logger.LogWarning("Maxio refused subscription {Reference}: HTTP {Status} {Errors}", reference, (int)ex.StatusCode, string.Join("; ", reasons));

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var message = reasons.Count > 0
                    ? "The billing provider declined the subscription: " + string.Join("; ", reasons)
                    : "The billing provider declined the subscription.";
                throw new BillingException(BillingFailureKind.Rejected, message, (int)ex.StatusCode, ex);
            }

            throw FromStatus(ex, "create subscription");
        }
        catch (Exception ex) when (IsUnknownOutcome(ex, ct))
        {
            return await SettleSubscriptionAsync(claim, reference, ex);
        }

        if (response.Subscription?.Id is not int id)
        {
            return await SettleSubscriptionAsync(claim, reference, null);
        }

        await _claims.CompleteAsync(claim, id, CancellationToken.None);
        _logger.LogInformation("Created Maxio subscription {SubscriptionId} ({Plan}) for customer {CustomerId}, reference {Reference}",
            id, plan.Handle, customerId, reference);
        return new SubscriptionEnrollment(ToSummary(response.Subscription), Created: true);
    }

    private async Task<SubscriptionEnrollment> SettleSubscriptionAsync(BillingClaim claim, string reference, Exception? cause)
    {
        _logger.LogWarning(cause, "Outcome of Maxio subscription create for {Reference} is unknown; re-reading by reference", reference);
        using var reconcile = new CancellationTokenSource(ReconciliationBudget);
        Subscription? found;
        try
        {
            found = await FindSubscriptionAsync(reference, reconcile.Token);
        }
        catch (Exception ex) when (ex is BillingException or SdkException or OperationCanceledException)
        {
            // The re-read failed too: the outcome stays unknown. Keep the claim (as Unknown) so no duplicate can be
            // created; the user's next request settles it.
            await MarkUnknownAsync(claim, ex);
            throw OutcomePending();
        }

        if (found?.Id is int id)
        {
            await _claims.CompleteAsync(claim, id, CancellationToken.None);
            _logger.LogInformation("Settled Maxio subscription {SubscriptionId} for reference {Reference}", id, reference);
            return new SubscriptionEnrollment(ToSummary(found), Created: true);
        }

        await ReleaseQuietlyAsync(claim);
        throw new BillingException(BillingFailureKind.Unavailable, "The billing provider could not be reached; no subscription was created. Please try again.", innerException: cause);
    }

    // ------------------------------------------------------------------ my subscriptions

    public async Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken);
        return await GuardAsync(() => GetSubscriptionsCoreAsync(subscriber, budget.Token), cancellationToken);
    }

    private async Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsCoreAsync(Subscriber subscriber, CancellationToken ct)
    {
        var userKey = UserKey(subscriber.UserName);
        await SettleUnknownClaimsAsync(userKey, ct);

        var customerClaim = await _claims.FindAsync(CustomerClaimKey(userKey), ct);
        var customerId = customerClaim is { State: BillingClaimState.Completed, ExternalId: int claimed }
            ? claimed
            : await FindCustomerIdAsync(CustomerReference(userKey), ct);
        if (customerId is not int id)
        {
            return Array.Empty<SubscriptionSummary>();
        }

        IReadOnlyList<SubscriptionResponse> items;
        try
        {
            items = await _maxio.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = id },
                cancellationToken: ct);
        }
        catch (ApiException<RawError> ex)
        {
            throw FromStatus(ex, "list customer subscriptions");
        }

        return items
            .Select(i => i.Subscription)
            .Where(s => s?.Id is not null)
            .Select(s => ToSummary(s!))
            .OrderByDescending(s => s.CreatedAt)
            .ToList();
    }

    /// <summary>
    /// Settles writes whose outcome was left unknown by an earlier request: found at Maxio → completed;
    /// definitely absent → released so the shopper can retry; still unreachable → left unknown for the next read.
    /// </summary>
    private async Task SettleUnknownClaimsAsync(string userKey, CancellationToken ct)
    {
        foreach (var claim in await _claims.ListUnknownAsync(userKey, ct))
        {
            try
            {
                int? found = claim.Kind == BillingClaimKinds.Customer
                    ? await FindCustomerIdAsync(claim.Reference, ct)
                    : (await FindSubscriptionAsync(claim.Reference, ct))?.Id;

                if (found is int externalId)
                {
                    await _claims.CompleteAsync(claim, externalId, CancellationToken.None);
                    _logger.LogInformation("Settled unknown {Kind} claim {ClaimKey} as {ExternalId}", claim.Kind, claim.Id, externalId);
                }
                else
                {
                    await _claims.ReleaseAsync(claim, CancellationToken.None);
                    _logger.LogInformation("Settled unknown {Kind} claim {ClaimKey}: not created at Maxio, released", claim.Kind, claim.Id);
                }
            }
            catch (Exception ex) when (ex is BillingException or SdkException)
            {
                _logger.LogWarning(ex, "Could not settle unknown {Kind} claim {ClaimKey}; will retry on next read", claim.Kind, claim.Id);
            }
        }
    }

    // ------------------------------------------------------------------ reads by reference

    /// <summary>The Maxio customer id for <paramref name="reference"/>, or null when Maxio has none (404).</summary>
    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _maxio.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return response.Customer.Id
                ?? throw new BillingException(BillingFailureKind.ProviderError, "The billing provider returned a customer without an id.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw FromStatus(ex, "read customer by reference");
        }
    }

    /// <summary>The Maxio subscription for <paramref name="reference"/>, or null when Maxio has none (404).</summary>
    private async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _maxio.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            return ex.Error.Match<Subscription?>(
                onNoContent: _ => null,
                otherwise: _ => throw FromStatus(ex, "find subscription by reference"));
        }
    }

    // ------------------------------------------------------------------ error boundary

    /// <summary>
    /// The one boundary where SDK failures become <see cref="BillingException"/>. Typed (Case A / Case B) errors are
    /// translated at each call site; this ladder catches everything else the SDK can raise.
    /// </summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> operation, CancellationToken callerToken)
    {
        try
        {
            return await operation();
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response (HTTP {Status}, target {Type})", (int)ex.StatusCode, ex.TargetType.Name);
            throw new BillingException(BillingFailureKind.ProviderError, "The billing provider returned a response that could not be processed.", (int)ex.StatusCode, ex);
        }
        catch (ApiException ex)
        {
            throw FromStatus(ex, "call");
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio did not answer within {Timeout}", ex.Timeout);
            throw new BillingException(BillingFailureKind.Unavailable, "The billing provider did not answer in time. Please try again.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio could not be reached");
            throw new BillingException(BillingFailureKind.Unavailable, "The billing provider could not be reached. Please try again.", innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex.InnerException ?? ex, "Maxio credentials are missing or could not be applied");
            throw new BillingException(BillingFailureKind.ProviderError, "The billing provider is not configured correctly.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            // Our own operation budget ran out (the caller did not cancel).
            _logger.LogWarning(ex, "Maxio operation exceeded its {Budget} budget", OperationBudget);
            throw new BillingException(BillingFailureKind.Unavailable, "The billing provider did not answer in time. Please try again.", innerException: ex);
        }
    }

    private BillingException FromStatus(ApiException ex, string operation)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio {Operation} failed with HTTP {Status}", operation, status);
        return status switch
        {
            429 => new BillingException(BillingFailureKind.Unavailable, "The billing provider is busy. Please try again shortly.", status, ex),
            401 or 403 => new BillingException(BillingFailureKind.ProviderError, "The billing provider rejected this application's credentials.", status, ex),
            _ => new BillingException(BillingFailureKind.ProviderError, "The billing provider could not complete the request.", status, ex),
        };
    }

    private BillingException ProviderError(ApiException ex, string operation, string message)
    {
        _logger.LogWarning("Maxio {Operation} failed with HTTP {Status}", operation, (int)ex.StatusCode);
        return new BillingException(BillingFailureKind.ProviderError, message, (int)ex.StatusCode, ex);
    }

    private static BillingException OutcomePending() => new(
        BillingFailureKind.OutcomePending,
        "Your request reached the billing provider but its outcome could not be confirmed yet. Check your subscriptions shortly; do not resubscribe.");

    /// <summary>
    /// A failure after which a write may still have landed: no usable response (connection/timeout), our budget
    /// expiring mid-call, or a 2xx body we could not read.
    /// </summary>
    private static bool IsUnknownOutcome(Exception ex, CancellationToken ct) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        OperationCanceledException => ct.IsCancellationRequested,
        ResponseDeserializationException rde => (int)rde.StatusCode is >= 200 and < 300,
        _ => false,
    };

    private async Task MarkUnknownAsync(BillingClaim claim, Exception cause)
    {
        _logger.LogError(cause, "Outcome of Maxio write {ClaimKey} (reference {Reference}) is UNKNOWN; it will be settled on the user's next request",
            claim.Id, claim.Reference);
        await _claims.MarkUnknownAsync(claim, CancellationToken.None);
    }

    /// <summary>
    /// The claimed write failed without an unknown outcome of its own. Release the claim so the shopper can retry —
    /// unless it was taken over from Unknown and Maxio was never re-read successfully: then the earlier write may
    /// still exist, so the claim goes back to Unknown.
    /// </summary>
    private async Task AbandonClaimAsync(ClaimAcquisition acquisition, bool confirmedAbsent, Exception cause)
    {
        if (acquisition.TookOverUnknown && !confirmedAbsent)
        {
            await MarkUnknownAsync(acquisition.Claim, cause);
            return;
        }

        await ReleaseQuietlyAsync(acquisition.Claim);
    }

    private async Task ReleaseQuietlyAsync(BillingClaim claim)
    {
        try
        {
            await _claims.ReleaseAsync(claim, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The lease expiry still frees an abandoned claim.
            _logger.LogError(ex, "Failed to release billing claim {ClaimKey}", claim.Id);
        }
    }

    private static string? DescribeCustomerErrors(CustomerErrorResponse1 body)
    {
        if (body.Errors is null) return null;
        if (body.Errors.TryGetListOfString(out var list)) return string.Join("; ", list);
        if (body.Errors.TryGetCustomerError(out var single)) return single.Customer;
        return body.Errors.TryGetUnknown(out var raw) ? raw.ToString() : null;
    }

    // ------------------------------------------------------------------ mapping & identity

    internal static SubscriptionSummary ToSummary(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit?.Value,
        s.State?.Value ?? "unknown",
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CurrentPeriodEndsAt,
        s.CreatedAt);

    private static (string FirstName, string LastName) NamesFor(Subscriber subscriber)
    {
        var at = subscriber.Email.IndexOf('@');
        var local = at > 0 ? subscriber.Email[..at] : subscriber.UserName;
        return (string.IsNullOrWhiteSpace(local) ? "eShop" : local, "eShopOnWeb Customer");
    }

    internal static string UserKey(string userName) => userName.Trim().ToLowerInvariant();

    internal static string CustomerReference(string userKey) => "eshop:" + userKey;

    internal static string SubscriptionReference(string userKey, string planHandle) => CustomerReference(userKey) + ":" + planHandle;

    internal static string CustomerClaimKey(string userKey) => "customer:" + userKey;

    internal static string SubscriptionClaimKey(string userKey, string planHandle) => "subscription:" + userKey + ":" + planHandle;

    private static CancellationTokenSource Budget(CancellationToken callerToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(OperationBudget);
        return cts;
    }
}
