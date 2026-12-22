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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SdkCustomer = MaxioAdvancedBilling.Models.Customer;
using SdkCustomerResponse = MaxioAdvancedBilling.Models.CustomerResponse;
using SdkProduct = MaxioAdvancedBilling.Models.Product;
using SdkProductFamilyResponse = MaxioAdvancedBilling.Models.ProductFamilyResponse;
using SdkProductResponse = MaxioAdvancedBilling.Models.ProductResponse;
using SdkSubscription = MaxioAdvancedBilling.Models.Subscription;
using SdkSubscriptionResponse = MaxioAdvancedBilling.Models.SubscriptionResponse;
using SdkCreateCustomer = MaxioAdvancedBilling.Models.CreateCustomer;
using SdkCreateCustomerRequest = MaxioAdvancedBilling.Models.CreateCustomerRequest;
using SdkCreateSubscription = MaxioAdvancedBilling.Models.CreateSubscription;
using SdkCreateSubscriptionRequest = MaxioAdvancedBilling.Models.CreateSubscriptionRequest;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing implementation of <see cref="ISubscriptionService"/>.
///
/// Duplicate prevention (DUPLICATE CLAIMS): one claim row per (user, plan), written through the
/// codebase's own EF store (CatalogContext) BEFORE any provider call — claim → SDK call → record
/// the result. The composite primary key is the refusal: the second claim raises a duplicate-key
/// violation at SaveChanges, caught before any Maxio call → 409. The claim is released when the
/// provider refuses the call, settled when the outcome is known, and kept (Unknown) when the
/// outcome is unknown — the next same-plan attempt settles it through FindSubscription by the
/// write's own reference (UNKNOWN OUTCOMES).
///
/// Error posture: every SDK call site carries the full catch ladder (typed Case-A errors, Case-B
/// RawError, ResponseDeserializationException — including the one that escapes a typed-only
/// ladder — connection/timeout, and AuthSchemeException) and converts to caller-safe exceptions;
/// no SDK or framework type crosses this boundary.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    /// <summary>Max per the request-record docs (values over 200 are coerced to 200).</summary>
    private const int PerPage = 200;

    /// <summary>Backstop against a provider that never signals the end of the collection.</summary>
    private const int MaxPages = 50;

    /// <summary>Total budget for one SDK call, retries included; per-attempt is options.Timeout.</summary>
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan FamilyIdCacheLifetime = TimeSpan.FromHours(1);

    // CreateCustomer requires first_name/last_name/email. The eShopOnWeb identity record carries
    // no name fields and the JWT carries only the username (an e-mail address in this app), so the
    // name fields are deterministic app placeholders and the e-mail is the caller's username.
    private const string CustomerFirstName = "eShop";
    private const string CustomerLastName = "Subscriber";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _catalogContext;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext catalogContext,
        IOptions<MaxioSettings> settings,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _catalogContext = catalogContext;
        _settings = settings;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Deterministic billing identity key derived from the caller's JWT username: 128 bits of the
    /// SHA-256 digest of the trimmed, lower-cased username, hex-encoded. Stable across processes
    /// and restarts; carries no PII; fits the claim's key column.
    /// </summary>
    public static string DeriveUserKey(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required to derive a billing identity.", nameof(userName));
        }

        var normalized = userName.Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private static string DeriveCustomerReference(string userKey) => userKey;

    private static string DeriveSubscriptionReference(string userKey, string planHandle) => $"{userKey}-{planHandle}";

    public async Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        return await ListPlansCoreAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var userKey = DeriveUserKey(userName);

        // Read-only fast path: no Maxio customer yet means the caller has never subscribed.
        // An unreadable provider throws below — absence is never reported for a failure.
        var customer = await FindCustomerByReferenceAsync(DeriveCustomerReference(userKey), cancellationToken);
        if (customer?.Id is not int customerId)
        {
            return Array.Empty<Subscription>();
        }

        IReadOnlyList<SdkSubscriptionResponse> response;
        try
        {
            response = await Bounded(
                token => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                    cancellationToken: token),
                cancellationToken);
        }
        catch (ApiException<RawError> ex) { throw MapRawError("listing subscriptions", ex); }
        catch (ResponseDeserializationException ex) { throw MapDeserializationError("listing subscriptions", ex); }
        catch (SdkConnectionException ex) { throw MapConnectionError("listing subscriptions", ex); }
        catch (AuthSchemeException ex) { throw MapAuthError("listing subscriptions", ex); }

        var subscriptions = new List<Subscription>();
        foreach (var item in response)
        {
            if (item.Subscription is not null)
            {
                subscriptions.Add(MapSubscription(item.Subscription));
            }
        }

        return subscriptions;
    }

    public async Task<SubscriptionResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionProviderException("A plan handle is required to subscribe.", 400);
        }

        planHandle = planHandle.Trim();
        var userKey = DeriveUserKey(userName);
        var subscriptionReference = DeriveSubscriptionReference(userKey, planHandle);

        // ── Claim: written BEFORE any Maxio call (claim → SDK call → record the result). ──────
        var claim = new SubscriptionClaim
        {
            UserKey = userKey,
            ProductHandle = planHandle,
            Status = SubscriptionClaimStatus.InFlight,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        SubscriptionResult? earlyReturn = null;

        try
        {
            _catalogContext.SubscriptionClaims.Add(claim);
            await _catalogContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (IsClaimRejection(ex))
        {
            // The store (or, for same-scope reuse, the change tracker) refused our claim INSERT —
            // another request already owns (user, plan). Detach the failed instance first: a tracked
            // failed entity would shadow the store's row in later queries and would be retried by
            // later saves. Then verify a claim row actually exists — the real conflict signal — before
            // resolving it; a refusal with no row was not a duplicate and is rethrown unchanged.
            try
            {
                _catalogContext.Entry(claim).State = EntityState.Detached;
            }
            catch (InvalidOperationException)
            {
                // The failed instance never reached the tracker; nothing to detach.
            }

            var existing = await _catalogContext.SubscriptionClaims.AsNoTracking()
                .FirstOrDefaultAsync(
                    c => c.UserKey == userKey && c.ProductHandle == planHandle,
                    cancellationToken);

            if (existing is null)
            {
                throw;
            }

            if (existing.Status == SubscriptionClaimStatus.InFlight)
            {
                // The hero double-click: a concurrent request is mid-flight; neither caller reaches
                // the provider twice for the same (user, plan).
                throw new DuplicateException($"A subscription request for plan '{planHandle}' is already in progress.");
            }

            // Succeeded/Unknown: settle from the provider before deciding.
            var reconciliation = await ReconcileSubscriptionAsync(subscriptionReference, cancellationToken);
            switch (reconciliation.Outcome)
            {
                case SubscriptionReconciliationOutcome.Found:
                    var reconciled = reconciliation.Subscription!;
                    await SettleClaimAsync(existing, reconciled.Id, cancellationToken);
                    _logger.LogInformation(
                        "Subscribe settled against the existing subscription: userKey={UserKey} plan={PlanHandle} subscriptionId={SubscriptionId}",
                        userKey, planHandle, reconciled.Id);
                    earlyReturn = new SubscriptionResult(MapSubscription(reconciled), AlreadyExisted: true);
                    break;
                case SubscriptionReconciliationOutcome.NotFound:
                    // Stale claim — take it over for a fresh attempt.
                    existing.Status = SubscriptionClaimStatus.InFlight;
                    existing.SubscriptionId = null;
                    _catalogContext.Update(existing);
                    await _catalogContext.SaveChangesAsync(cancellationToken);
                    claim = existing;
                    break;
                default:
                    throw new SubscriptionOutcomeUnknownException(
                        $"The state of a previous subscription request for plan '{planHandle}' could not be determined; try again shortly.");
            }
        }

        if (earlyReturn is not null)
        {
            return earlyReturn;
        }

        _logger.LogInformation(
            "Subscribe claim taken: userKey={UserKey} plan={PlanHandle}", userKey, planHandle);

        // ── Validate the plan against the family's product set (CROSS-OPERATION INVARIANT 1:
        // the handle must be one the family's product list offers — the same read that backs
        // GET /api/subscription-plans; a single-item lookup would not prove this app offers it). ──
        try
        {
            var offeredPlans = await ListPlansCoreAsync(cancellationToken);
            if (!offeredPlans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase)))
            {
                throw new SubscriptionProviderException($"Plan '{planHandle}' is not an available subscription plan.", 400);
            }
        }
        catch
        {
            // The call was refused (unknown handle) or the validation read failed — release the
            // claim so the caller can retry; a released claim never masks a duplicate.
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }

        // ── Ensure the customer exists for the caller's identity (idempotent by reference). ────
        SdkCustomer customer;
        try
        {
            customer = await EnsureCustomerAsync(userKey, userName, claim, cancellationToken);
        }
        catch (SubscriptionProviderException)
        {
            // The provider refused the call — release the claim so the caller can retry.
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        // SubscriptionOutcomeUnknownException passes through: the claim was marked Unknown inside.

        // ── Enroll: the write. The reference on it is the reconciliation key (INVARIANT 4). ────
        SdkSubscriptionResponse? response = null;
        try
        {
            response = await Bounded(
                token => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new SdkCreateSubscriptionRequest
                        {
                            Subscription = new SdkCreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customer.Id,
                                Reference = subscriptionReference,
                                // The offered plans are configured "payment method not required"
                                // (require_credit_card = false). Chargify otherwise assesses and
                                // attempts the initial balance at creation and refuses to create the
                                // subscription when no card can be charged; invoiced collection bills
                                // the period without a payment method, so enrollment completes with no
                                // card capture / 3-DS. Verified against the sandbox (remittance → 201,
                                // state=active, normal period end). Relationship-Invoicing method; the
                                // site accepted it. See maxio-advanced-billing-plan.md §R8.
                                PaymentCollectionMethod = CollectionMethod.Remittance
                            }
                        }
                    },
                    cancellationToken: token),
                cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            _logger.LogWarning(
                "Maxio rejected the subscription request: userKey={UserKey} plan={PlanHandle} status={StatusCode}",
                userKey, planHandle, (int)ex.StatusCode);
            throw MapCreateSubscriptionError(ex);
        }
        catch (ResponseDeserializationException ex) when (IsSuccessStatus(ex.StatusCode))
        {
            // An unreadable success body on a write: the outcome is unknown — settle by reference.
            var settled = await SettleUnknownSubscriptionAsync(
                claim, subscriptionReference, "Maxio's response to the subscription request could not be read", ex, cancellationToken);
            _logger.LogInformation(
                "Subscription settled after an unreadable response: userKey={UserKey} plan={PlanHandle} subscriptionId={SubscriptionId}",
                userKey, planHandle, settled.Id);
            return new SubscriptionResult(MapSubscription(settled), AlreadyExisted: true);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            _logger.LogError(ex, "Maxio returned an error body that could not be deserialized for the subscription request.");
            throw new SubscriptionProviderException(
                "The billing provider returned a response that could not be processed; the request was rejected.",
                NullableStatus(ex), ex);
        }
        catch (SdkConnectionException ex)
        {
            // The write may still have landed — settle by the write's own reference before reporting.
            var settled = await SettleUnknownSubscriptionAsync(
                claim, subscriptionReference, "The connection to Maxio failed during the subscription request", ex, cancellationToken);
            _logger.LogInformation(
                "Subscription settled after a connection failure: userKey={UserKey} plan={PlanHandle} subscriptionId={SubscriptionId}",
                userKey, planHandle, settled.Id);
            return new SubscriptionResult(MapSubscription(settled), AlreadyExisted: true);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            _logger.LogError(ex, "Maxio credentials are missing or rejected for the subscription request.");
            throw new SubscriptionProviderException("Billing provider credentials are missing or rejected.", null, ex);
        }

        if (response!.Subscription is null)
        {
            // A 2xx with no subscription member is a shape drift, not a confirmed creation.
            var settled = await SettleUnknownSubscriptionAsync(
                claim, subscriptionReference, "Maxio returned no subscription for a successful request", null, cancellationToken);
            return new SubscriptionResult(MapSubscription(settled), AlreadyExisted: true);
        }

        var created = response.Subscription;
        await SettleClaimAsync(claim, created.Id, cancellationToken);
        _logger.LogInformation(
            "Subscription created: userKey={UserKey} plan={PlanHandle} subscriptionId={SubscriptionId} state={State} nextBillingAt={NextBillingAt}",
            userKey, planHandle, created.Id, created.State?.Value, created.CurrentPeriodEndsAt);
        return new SubscriptionResult(MapSubscription(created), AlreadyExisted: false);
    }

    private async Task<SdkCustomer> EnsureCustomerAsync(
        string userKey, string userName, SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        var reference = DeriveCustomerReference(userKey);

        // Read-only fast path: the customer may already exist (first subscribe or a prior run).
        var existing = await FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation("Maxio customer resolved: userKey={UserKey} customerId={CustomerId}", userKey, existing.Id);
            return existing;
        }

        SdkCustomerResponse response;
        try
        {
            response = await Bounded(
                token => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new SdkCreateCustomerRequest
                        {
                            Customer = new SdkCreateCustomer
                            {
                                FirstName = CustomerFirstName,
                                LastName = CustomerLastName,
                                Email = userName.Trim(),
                                Reference = reference
                            }
                        }
                    },
                    cancellationToken: token),
                cancellationToken);
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Provider-side uniqueness: "you can only create one customer for a given reference
            // value". A 422 here most likely means the reference already exists — adopt it.
            var adopted = await FindCustomerByReferenceAsync(reference, cancellationToken);
            if (adopted is not null)
            {
                _logger.LogInformation(
                    "Maxio customer adopted after a duplicate-reference rejection: userKey={UserKey} customerId={CustomerId}",
                    userKey, adopted.Id);
                return adopted;
            }

            throw MapCreateCustomerError(ex);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw MapCreateCustomerError(ex);
        }
        catch (ResponseDeserializationException ex) when (IsSuccessStatus(ex.StatusCode))
        {
            return await SettleUnknownCustomerAsync(
                claim, reference, "Maxio's response to the customer request could not be read", ex, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an error body that could not be deserialized for the customer request.");
            throw new SubscriptionProviderException(
                "The billing provider returned a response that could not be processed; the customer request was rejected.",
                NullableStatus(ex), ex);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleUnknownCustomerAsync(
                claim, reference, "The connection to Maxio failed during the customer request", ex, cancellationToken);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or rejected for the customer request.");
            throw new SubscriptionProviderException("Billing provider credentials are missing or rejected.", null, ex);
        }

        if (response.Customer is null)
        {
            return await SettleUnknownCustomerAsync(
                claim, reference, "Maxio returned no customer for a successful request", null, cancellationToken);
        }

        _logger.LogInformation("Maxio customer created: userKey={UserKey} customerId={CustomerId}", userKey, response.Customer.Id);
        return response.Customer;
    }

    /// <summary>
    /// The paged walk behind GET /api/subscription-plans — and the read the subscribe handler
    /// validates a requested plan handle against (CROSS-OPERATION INVARIANT 1). No SDK paging
    /// helper exists for this operation: an empty or short page ends the walk, under a page cap
    /// that logs AND throws rather than silently truncating.
    /// </summary>
    private async Task<IReadOnlyList<SubscriptionPlan>> ListPlansCoreAsync(CancellationToken cancellationToken)
    {
        var familyId = await ResolveProductFamilyIdAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();
        var page = 1;

        while (true)
        {
            IReadOnlyList<SdkProductResponse> batch;
            try
            {
                batch = await Bounded(
                    token => _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = familyId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            Page = page,
                            PerPage = PerPage
                        },
                        cancellationToken: token),
                    cancellationToken);
            }
            // R2 is Case A (typed): ListProductsForProductFamilyError — TryGetString [404] / TryGetRawError fallback.
            catch (ApiException<ListProductsForProductFamilyError> ex) { throw MapListProductsError("listing subscription plans", ex); }
            catch (ResponseDeserializationException ex) { throw MapDeserializationError("listing subscription plans", ex); }
            catch (SdkConnectionException ex) { throw MapConnectionError("listing subscription plans", ex); }
            catch (AuthSchemeException ex) { throw MapAuthError("listing subscription plans", ex); }

            foreach (var item in batch)
            {
                if (item.Product is not null)
                {
                    plans.Add(MapPlan(item.Product));
                }
            }

            if (batch.Count < PerPage)
            {
                return plans;
            }

            page++;
            if (page > MaxPages)
            {
                _logger.LogWarning(
                    "Subscription plan listing exceeded the page cap of {MaxPages}; refusing to return a truncated catalog.", MaxPages);
                throw new InvalidOperationException(
                    $"Listing subscription plans exceeded {MaxPages} pages; the product family catalog is too large to page through.");
            }
        }
    }

    /// <summary>
    /// Resolves the configured product family handle to its numeric id (ListComponentsForProductFamily-
    /// style int-only consumers and the products walk both need it; numeric ids may be stale, so it is
    /// resolved at runtime from ListProductFamilies and cached — never hard-coded).
    /// </summary>
    private async Task<int> ResolveProductFamilyIdAsync(CancellationToken cancellationToken)
    {
        var handle = _settings.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new InvalidOperationException($"{MaxioSettings.SectionName}:ProductFamilyHandle is not configured.");
        }

        var cacheKey = $"maxio:product-family-id:{handle}";
        if (_cache.TryGetValue(cacheKey, out int cachedId))
        {
            return cachedId;
        }

        IReadOnlyList<SdkProductFamilyResponse> families;
        try
        {
            families = await Bounded(
                token => _client.ProductFamilies.ListProductFamilies(
                    new ListProductFamiliesRequest(),
                    cancellationToken: token),
                cancellationToken);
        }
        catch (ApiException<RawError> ex) { throw MapRawError("resolving the product family", ex); }
        catch (ResponseDeserializationException ex) { throw MapDeserializationError("resolving the product family", ex); }
        catch (SdkConnectionException ex) { throw MapConnectionError("resolving the product family", ex); }
        catch (AuthSchemeException ex) { throw MapAuthError("resolving the product family", ex); }

        foreach (var item in families)
        {
            if (item.ProductFamily?.Id is int id &&
                string.Equals(item.ProductFamily.Handle, handle, StringComparison.OrdinalIgnoreCase))
            {
                _cache.Set(cacheKey, id, FamilyIdCacheLifetime);
                return id;
            }
        }

        throw new InvalidOperationException(
            $"Product family '{handle}' ({MaxioSettings.SectionName}:ProductFamilyHandle) was not found on the configured Maxio site.");
    }

    /// <summary>
    /// Looks a customer up by reference. A 404 is the declared "no such reference" signal (the
    /// not-found status is UNVERIFIED for this operation — treated as absent defensively; every
    /// other error status is a failure). An unreadable body is never mapped onto absence.
    /// </summary>
    private async Task<SdkCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var result = await Bounded(
                token => _client.Customers.ReadCustomerByReferenceAsResult(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: token),
                cancellationToken);

            if (result.TryGetResponse(out var response))
            {
                return response.Customer;
            }

            if (result.TryGetError(out var error))
            {
                if (error.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                _logger.LogWarning("Maxio customer lookup by reference failed: HTTP {StatusCode}", (int)error.StatusCode);
                throw new SubscriptionProviderException(
                    "The billing provider could not be reached for the customer lookup.", (int)error.StatusCode);
            }

            return null;
        }
        catch (SdkConnectionException ex)
        {
            throw MapConnectionError("reading the customer by reference", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationError("reading the customer by reference", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuthError("reading the customer by reference", ex);
        }
    }

    /// <summary>
    /// Re-reads the subscription by the reference the write set (the claim's own key derivation —
    /// never a separately generated value). Swallows its own failures into Unknown: a reconciliation
    /// read that fails leaves the outcome unknown, it does not convert it into absence.
    /// </summary>
    private async Task<(SubscriptionReconciliationOutcome Outcome, SdkSubscription? Subscription)> ReconcileSubscriptionAsync(
        string reference, CancellationToken cancellationToken)
    {
        try
        {
            var result = await Bounded(
                token => _client.Subscriptions.FindSubscriptionAsResult(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: token),
                cancellationToken);

            if (result.TryGetResponse(out var response))
            {
                if (response.Subscription is not null)
                {
                    return (SubscriptionReconciliationOutcome.Found, response.Subscription);
                }

                // A 2xx with no subscription member is shape drift, not a confirmed absence.
                return (SubscriptionReconciliationOutcome.Unknown, null);
            }

            if (result.TryGetError(out var error))
            {
                if (error.TryGetNoContent(out _))
                {
                    return (SubscriptionReconciliationOutcome.NotFound, null);
                }

                var status = error.TryGetRawError(out var raw) ? (int?)raw.StatusCode : null;
                _logger.LogWarning("Subscription reconciliation lookup by reference failed: HTTP {StatusCode}", status);
                return (SubscriptionReconciliationOutcome.Unknown, null);
            }

            return (SubscriptionReconciliationOutcome.Unknown, null);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Subscription reconciliation lookup could not reach the provider.");
            return (SubscriptionReconciliationOutcome.Unknown, null);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Subscription reconciliation lookup returned an unreadable response.");
            return (SubscriptionReconciliationOutcome.Unknown, null);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or rejected during reconciliation.");
            return (SubscriptionReconciliationOutcome.Unknown, null);
        }
    }

    /// <summary>
    /// Settles a write whose outcome is unknown: re-read by the write's reference; found → the
    /// claim is settled and the subscription returned; not settled → the claim is KEPT as Unknown
    /// (the next same-plan attempt settles it) and an unknown-outcome exception is raised.
    /// </summary>
    private async Task<SdkSubscription> SettleUnknownSubscriptionAsync(
        SubscriptionClaim claim, string reference, string reason, Exception? cause, CancellationToken cancellationToken)
    {
        var reconciliation = await ReconcileSubscriptionAsync(reference, cancellationToken);
        if (reconciliation.Outcome == SubscriptionReconciliationOutcome.Found)
        {
            await SettleClaimAsync(claim, reconciliation.Subscription!.Id, cancellationToken);
            return reconciliation.Subscription;
        }

        await MarkClaimUnknownAsync(claim, cancellationToken);
        throw new SubscriptionOutcomeUnknownException(
            $"{reason}; the subscription's state could not be confirmed. Try again shortly — a retry will settle it.", cause);
    }

    private async Task<SdkCustomer> SettleUnknownCustomerAsync(
        SubscriptionClaim claim, string reference, string reason, Exception? cause, CancellationToken cancellationToken)
    {
        SdkCustomer? found = null;
        try
        {
            found = await FindCustomerByReferenceAsync(reference, cancellationToken);
        }
        catch (SubscriptionProviderException)
        {
            // The settling read itself failed — the outcome stays unknown; do not convert it.
        }

        if (found is not null)
        {
            return found;
        }

        await MarkClaimUnknownAsync(claim, cancellationToken);
        throw new SubscriptionOutcomeUnknownException(
            $"{reason}; the customer's state could not be confirmed. Try again shortly — a retry will settle it.", cause);
    }

    private async Task SettleClaimAsync(SubscriptionClaim claim, int? subscriptionId, CancellationToken cancellationToken)
    {
        Track(claim);
        claim.Status = SubscriptionClaimStatus.Succeeded;
        claim.SubscriptionId = subscriptionId;
        try
        {
            await _catalogContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // The provider acted; a claim-bookkeeping failure must not fail the caller's request.
            _logger.LogError(
                ex, "Failed to settle subscription claim: userKey={UserKey} plan={PlanHandle}",
                claim.UserKey, claim.ProductHandle);
        }
    }

    private async Task MarkClaimUnknownAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        Track(claim);
        claim.Status = SubscriptionClaimStatus.Unknown;
        try
        {
            await _catalogContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex, "Failed to mark subscription claim Unknown: userKey={UserKey} plan={PlanHandle}",
                claim.UserKey, claim.ProductHandle);
        }
    }

    /// <summary>
    /// Claims loaded AsNoTracking (the conflict path) are detached; attaching them as Modified
    /// before a save keeps the status transition persisted.
    /// </summary>
    private void Track(SubscriptionClaim claim)
    {
        if (_catalogContext.Entry(claim).State == EntityState.Detached)
        {
            _catalogContext.Update(claim);
        }
    }

    /// <summary>Releases the claim when the provider refused the call (best-effort; never masks the original error).</summary>
    private async Task ReleaseClaimAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        try
        {
            _catalogContext.SubscriptionClaims.Remove(claim);
            await _catalogContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex, "Failed to release subscription claim: userKey={UserKey} plan={PlanHandle}",
                claim.UserKey, claim.ProductHandle);
        }
    }

    /// <summary>
    /// True when the claim INSERT was refused because the (UserKey, ProductHandle) composite key
    /// already exists. The refusal surfaces differently per store: a provider-wrapped
    /// <see cref="DbUpdateException"/> on SQL Server, a raw <see cref="ArgumentException"/> from the
    /// in-memory store's dictionary, and an <see cref="InvalidOperationException"/> from the change
    /// tracker's identity map when a scope reuses an already-tracked key. The caller verifies a
    /// claim row actually exists before treating any of these as a conflict.
    /// </summary>
    private static bool IsClaimRejection(Exception ex) => ex switch
    {
        DbUpdateException => true,
        ArgumentException argEx => argEx.Message.Contains("already been added", StringComparison.OrdinalIgnoreCase),
        InvalidOperationException invEx => invEx.Message.Contains("same key value", StringComparison.OrdinalIgnoreCase)
            || invEx.Message.Contains("already being tracked", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private SubscriptionProviderException MapListProductsError(string operation, ApiException<ListProductsForProductFamilyError> ex)
    {
        var status = (int)ex.StatusCode;
        // Carry the typed body's detail into the log (a 404 string, else the raw status); the
        // caller-safe message carries the status.
        var detail = ex.Error.Match<string>(
            onString: s => s,
            otherwise: raw => $"HTTP {(int)raw.StatusCode}");
        _logger.LogWarning("Maxio {Operation} failed: {Detail}", operation, detail);
        return new SubscriptionProviderException(
            $"The billing provider rejected {operation} (HTTP {status}).", status, ex);
    }

    private SubscriptionProviderException MapCreateSubscriptionError(ApiException<CreateSubscriptionError> ex)
    {
        var message = ex.Error.Match(
            onErrorListResponseModel: errors =>
                $"Maxio rejected the subscription request: {string.Join("; ", errors.Errors)}",
            otherwise: raw =>
                $"Maxio rejected the subscription request (HTTP {(int)raw.StatusCode}).");
        return new SubscriptionProviderException(message, (int)ex.StatusCode, ex);
    }

    private SubscriptionProviderException MapCreateCustomerError(ApiException<CreateCustomerError> ex)
    {
        var message = ex.Error.Match(
            onCustomerErrorResponseModel: _ =>
                $"Maxio rejected the customer creation (HTTP {(int)ex.StatusCode}).",
            otherwise: raw =>
                $"Maxio rejected the customer creation (HTTP {(int)raw.StatusCode}).");
        return new SubscriptionProviderException(message, (int)ex.StatusCode, ex);
    }

    private SubscriptionProviderException MapRawError(string operation, ApiException<RawError> ex)
    {
        _logger.LogWarning("Maxio {Operation} failed: HTTP {StatusCode}", operation, (int)ex.StatusCode);
        return new SubscriptionProviderException(
            $"The billing provider rejected {operation} (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode, ex);
    }

    private SubscriptionProviderException MapDeserializationError(string operation, ResponseDeserializationException ex)
    {
        _logger.LogError(ex, "Maxio {Operation} returned a body that could not be deserialized.", operation);
        return new SubscriptionProviderException(
            "The billing provider returned a response that could not be processed.", NullableStatus(ex), ex);
    }

    private SubscriptionProviderException MapConnectionError(string operation, SdkConnectionException ex)
    {
        _logger.LogError(ex, "Maxio {Operation} could not reach the provider.", operation);
        return new SubscriptionProviderException("The billing provider is unreachable.", null, ex);
    }

    private SubscriptionProviderException MapAuthError(string operation, AuthSchemeException ex)
    {
        _logger.LogError(ex, "Maxio {Operation} failed: credentials missing or rejected.", operation);
        return new SubscriptionProviderException("Billing provider credentials are missing or rejected.", null, ex);
    }

    // ApiException.StatusCode is a non-nullable required member — always present, even on
    // ResponseDeserializationException.
    private static int NullableStatus(ApiException ex) => (int)ex.StatusCode;

    private static bool IsSuccessStatus(HttpStatusCode status) =>
        (int)status is >= 200 and < 300;

    private static SubscriptionPlan MapPlan(SdkProduct product) => new(
        product.Id,
        product.Handle,
        product.Name,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit?.Value);

    private static Subscription MapSubscription(SdkSubscription subscription) => new(
        subscription.Id,
        subscription.State?.Value,
        subscription.CurrentPeriodEndsAt,
        subscription.ProductPriceInCents,
        subscription.Reference,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.Customer?.Id);

    /// <summary>
    /// The one home for the total budget: links the caller's token (a disconnected client stops the
    /// outbound work) and bounds the whole call — retries included. Our budget firing is reported as
    /// a provider timeout; the caller's own cancellation passes through untouched.
    /// </summary>
    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(CallBudget);
        try
        {
            return await call(linked.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && linked.IsCancellationRequested)
        {
            throw new SubscriptionProviderException(
                $"The billing provider did not answer within {CallBudget.TotalSeconds:0} s.", null, ex);
        }
    }
}

internal enum SubscriptionReconciliationOutcome
{
    Found,
    NotFound,
    Unknown
}