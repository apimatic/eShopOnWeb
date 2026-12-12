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
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Subscription billing with Maxio Advanced Billing as the system of record.
/// <para>
/// Duplicate prevention: every write is preceded by a claim in this app's own store (<see cref="IBillingClaimStore"/>)
/// whose primary key refuses a second concurrent caller — claim → SDK call → record the result. Writes are sent
/// exactly once (POST is never resent by the SDK); an ambiguous outcome is settled by reading back from Maxio by the
/// reference the write carried, never reported as a plain failure.
/// </para>
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    internal const string CatalogCacheKey = "maxio:subscription-plan-catalog";
    internal const string CollectionMethodCacheKey = "maxio:site-collection-method";
    internal const int CatalogPageSize = 200; // Maxio's per_page maximum.

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IBillingClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IBillingClaimStore claims,
        UserManager<ApplicationUser> users,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        TimeProvider clock,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _users = users;
        _cache = cache;
        _settings = settings.Value;
        _clock = clock;
        _logger = logger;
    }

    private DateTimeOffset Now => _clock.GetUtcNow();
    private TimeSpan PendingTimeout => TimeSpan.FromSeconds(_settings.PendingClaimTimeoutSeconds);

    // ---------------------------------------------------------------------------------------------------------
    // Plans
    // ---------------------------------------------------------------------------------------------------------

    public async Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(CatalogCacheKey, out SubscriptionPlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var catalog = await LoadCatalogAsync(cancellationToken);
        if (!catalog.Truncated && _settings.CatalogCacheSeconds > 0)
        {
            _cache.Set(CatalogCacheKey, catalog, TimeSpan.FromSeconds(_settings.CatalogCacheSeconds));
        }

        return catalog;
    }

    /// <summary>
    /// Walks the configured product family page by page. The SDK does not page this list for us, so the loop is
    /// bounded by <see cref="MaxioSettings.CatalogMaxPages"/> and the read budget; hitting the page cap sets
    /// <see cref="SubscriptionPlanCatalog.Truncated"/> so callers know the list may be incomplete.
    /// </summary>
    private async Task<SubscriptionPlanCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var truncated = false;
        using var budget = Budget(cancellationToken, _settings.ReadBudgetSeconds);

        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> batch;
            try
            {
                batch = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = _settings.ProductFamilyIdForApi,
                        Page = page,
                        PerPage = CatalogPageSize,
                    },
                    cancellationToken: budget.Token);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogError("Maxio product family {ProductFamily} was not found (HTTP 404). Check Maxio:ProductFamilyHandle.",
                    _settings.ProductFamilyHandle);
                throw new BillingException(BillingErrorKind.ProviderFailure,
                    "Subscription plans are not available right now.", ex);
            }
            catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
            {
                throw Translate(ex, "list subscription plans", cancellationToken);
            }

            products.AddRange(batch.Select(r => r.Product));
            if (batch.Count < CatalogPageSize)
            {
                break;
            }

            if (page >= _settings.CatalogMaxPages)
            {
                truncated = true;
                _logger.LogWarning("Maxio plan catalog read stopped at the page cap ({Pages} pages of {PageSize}); the catalog may be incomplete.",
                    page, CatalogPageSize);
                break;
            }
        }

        var plans = new List<SubscriptionPlan>();
        foreach (var product in products)
        {
            if (string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
            {
                continue;
            }

            if (product.RequireCreditCard == true)
            {
                // This flow has no card capture, so a plan that demands a payment method cannot be offered.
                _logger.LogInformation("Maxio product {Handle} requires a payment method and is not offered.", product.Handle);
                continue;
            }

            plans.Add(new SubscriptionPlan(
                product.Id,
                product.Handle,
                product.Name ?? product.Handle,
                product.Description,
                product.PriceInCents ?? 0,
                product.Interval,
                product.IntervalUnit?.Value));
        }

        return new SubscriptionPlanCatalog(plans.OrderBy(p => p.PriceInCents).ToList(), truncated);
    }

    /// <summary>Cross-operation invariant: a plan handle is accepted only if this app's catalog offers it.</summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingErrorKind.InvalidRequest, "A plan handle is required.");
        }

        var catalog = await GetPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        if (catalog.Truncated)
        {
            throw new BillingException(BillingErrorKind.ProviderUnavailable,
                "The plan catalog could not be read completely; please try again later.");
        }

        throw new BillingException(BillingErrorKind.InvalidRequest,
            $"'{planHandle}' is not an available subscription plan. See GET /api/subscription-plans.");
    }

    /// <summary>
    /// The payment collection method valid for this site's invoicing architecture: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on statement-based sites. Read once per process (ReadSite) and cached.
    /// </summary>
    private async Task<CollectionMethod> GetCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CollectionMethodCacheKey, out CollectionMethod? cached) && cached is not null)
        {
            return cached;
        }

        Site site;
        using (var budget = Budget(cancellationToken, _settings.ReadBudgetSeconds))
        {
            try
            {
                site = (await _client.Sites.ReadSite(cancellationToken: budget.Token)).Site;
            }
            catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
            {
                throw Translate(ex, "read site", cancellationToken);
            }
        }

        if (site.RelationshipInvoicingEnabled is null)
        {
            _logger.LogWarning("Maxio site did not report relationship_invoicing_enabled; assuming a statement-based site.");
        }

        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        _logger.LogInformation("Maxio site {Subdomain}: test site = {Test}, relationship invoicing = {RelationshipInvoicing}; subscriptions use '{CollectionMethod}' collection.",
            site.Subdomain, site.Test, site.RelationshipInvoicingEnabled, method.Value);
        _cache.Set(CollectionMethodCacheKey, method);
        return method;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Subscribe
    // ---------------------------------------------------------------------------------------------------------

    public async Task<SubscribeOutcome> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        var user = await ResolveShopperAsync(userName);
        var reference = CustomerReference(user);
        var plan = await RequireOfferedPlanAsync(planHandle, cancellationToken);
        // Cross-operation invariant: the collection method must suit the site's invoicing architecture (ReadSite).
        // Read before any claim or write; never fall back to an unread default.
        var collectionMethod = await GetCollectionMethodAsync(cancellationToken);
        var customerId = await EnsureCustomerAsync(user, reference, cancellationToken);

        // Claim the enrollment before anything is sent; the PK refuses a second concurrent subscribe for this shopper.
        var claim = SubscriptionEnrollment.Claim(reference, plan.Handle, customerId, Now);
        if (await _claims.TryAddAsync(claim, cancellationToken))
        {
            return await EnrollAsync(claim, plan, customerId, collectionMethod, cancellationToken);
        }

        var existing = await _claims.FindAsync<SubscriptionEnrollment>(reference, cancellationToken)
            ?? throw new BillingException(BillingErrorKind.Conflict,
                "A subscription request for your account is already in progress. Please retry in a moment.");
        return await ResolveExistingEnrollmentAsync(existing, plan, customerId, collectionMethod, cancellationToken);
    }

    private async Task<SubscribeOutcome> ResolveExistingEnrollmentAsync(
        SubscriptionEnrollment existing, SubscriptionPlan plan, int customerId, CollectionMethod collectionMethod, CancellationToken cancellationToken)
    {
        if (existing.Status == BillingClaimStatus.Pending && !existing.IsStale(Now, PendingTimeout))
        {
            throw new BillingException(BillingErrorKind.Conflict,
                "A subscription request for your account is already in progress. Please retry in a moment.");
        }

        if (existing.Status != BillingClaimStatus.Confirmed)
        {
            // An abandoned or unconfirmed attempt: settle it from Maxio before deciding anything.
            var settled = await SettleEnrollmentAsync(existing, cancellationToken);
            if (settled is null)
            {
                // Confirmed never created: take the claim over for a fresh attempt.
                if (!await _claims.TryUpdateAsync(existing, e => e.Restart(plan.Handle, customerId, Now), cancellationToken))
                {
                    throw InProgress();
                }

                return await EnrollAsync(existing, plan, customerId, collectionMethod, cancellationToken);
            }
        }

        // Confirmed enrollment: is that subscription still live at Maxio?
        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        var current = subscriptions.FirstOrDefault(s => s.Id == existing.ProviderSubscriptionId);
        if (current is not null && IsLive(current.State))
        {
            if (string.Equals(current.Product?.Handle ?? existing.PlanHandle, plan.Handle, StringComparison.Ordinal))
            {
                return new SubscribeOutcome(SubscribeOutcomeKind.AlreadySubscribed, ToSummary(current), plan.Handle);
            }

            throw new BillingException(BillingErrorKind.Conflict,
                $"You already have an active subscription to '{current.Product?.Handle ?? existing.PlanHandle}'. Changing plans is not supported.");
        }

        // The previous subscription ended (or no longer exists): start a new enrollment under the same claim.
        if (!await _claims.TryUpdateAsync(existing, e => e.Restart(plan.Handle, customerId, Now), cancellationToken))
        {
            throw InProgress();
        }

        return await EnrollAsync(existing, plan, customerId, collectionMethod, cancellationToken);
    }

    /// <summary>Creates the subscription. The caller owns <paramref name="claim"/> in <see cref="BillingClaimStatus.Pending"/>.</summary>
    private async Task<SubscribeOutcome> EnrollAsync(
        SubscriptionEnrollment claim, SubscriptionPlan plan, int customerId, CollectionMethod collectionMethod, CancellationToken cancellationToken)
    {
        // Provider-side guard: local claims do not survive a restart of the in-memory store, so before creating,
        // adopt a live subscription the customer already holds instead of creating a second one.
        IReadOnlyList<Subscription> current;
        try
        {
            current = await ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        }
        catch
        {
            await ReleaseAsync(claim);
            throw;
        }

        var live = current.Where(s => s.Id is not null && IsLive(s.State)).ToList();
        if (live.Count > 0)
        {
            var samePlan = live.FirstOrDefault(s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal));
            var adopt = samePlan ?? live[0];
            await _claims.TryUpdateAsync(claim, e => e.Confirm(adopt.Id!.Value, adopt.Product?.Handle ?? plan.Handle, adopt.Reference, Now), CancellationToken.None);
            _logger.LogInformation("Customer {CustomerReference} already holds live Maxio subscription {SubscriptionId}; adopted instead of creating.",
                claim.CustomerReference, adopt.Id);
            if (samePlan is not null)
            {
                return new SubscribeOutcome(SubscribeOutcomeKind.AlreadySubscribed, ToSummary(samePlan), plan.Handle);
            }

            throw new BillingException(BillingErrorKind.Conflict,
                $"You already have an active subscription to '{adopt.Product?.Handle}'. Changing plans is not supported.");
        }

        _logger.LogInformation("Creating Maxio subscription {SubscriptionReference} on plan {PlanHandle} for customer {CustomerId} ({CollectionMethod}).",
            claim.SubscriptionReference, plan.Handle, customerId, collectionMethod.Value);
        using var budget = Budget(cancellationToken, _settings.WriteBudgetSeconds);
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
                            Reference = claim.SubscriptionReference,
                            // No card is captured in this flow, so subscriptions are invoice-paid (never "automatic",
                            // which Maxio refuses for a paid plan without a payment method on file).
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                cancellationToken: budget.Token);

            if (response.Subscription?.Id is int subscriptionId)
            {
                await _claims.TryUpdateAsync(claim, e => e.Confirm(subscriptionId, plan.Handle, claim.SubscriptionReference, Now), CancellationToken.None);
                _logger.LogInformation("Created Maxio subscription {SubscriptionId} ({SubscriptionReference}), state {State}.",
                    subscriptionId, claim.SubscriptionReference, response.Subscription.State?.Value);
                return new SubscribeOutcome(SubscribeOutcomeKind.Created, ToSummary(response.Subscription), plan.Handle);
            }

            _logger.LogWarning("Maxio accepted subscription {SubscriptionReference} but returned no subscription; reading it back.",
                claim.SubscriptionReference);
            return await SettleAmbiguousSubscriptionCreateAsync(claim, plan, null, cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            // Maxio refused the request: nothing was created. Release the claim so the shopper can retry.
            var errors = ex.Error.Match(
                onErrorListResponse1: body => body.Errors,
                otherwise: raw => (IReadOnlyList<string>)Array.Empty<string>());
            _logger.LogWarning("Maxio refused subscription {SubscriptionReference}: HTTP {Status} {Errors}",
                claim.SubscriptionReference, (int)ex.StatusCode, string.Join("; ", errors));
            await ReleaseAsync(claim);
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new BillingException(BillingErrorKind.Rejected,
                    errors.Count > 0 ? "The subscription was declined: " + string.Join("; ", errors) : "The subscription was declined.", ex);
            }

            throw Translate(ex, "create subscription", cancellationToken);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            await ReleaseAsync(claim);
            throw Translate(ex, "create subscription", cancellationToken);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseAsync(claim); // Nothing was sent.
            throw Translate(ex, "create subscription", cancellationToken);
        }
        catch (Exception ex) when (IsAmbiguousWriteFailure(ex))
        {
            return await SettleAmbiguousSubscriptionCreateAsync(claim, plan, ex, cancellationToken);
        }
    }

    /// <summary>
    /// The create may or may not have landed (connection lost, timeout, provider 5xx, unreadable 2xx). Settle it here,
    /// by looking the subscription up by the reference the create carried.
    /// </summary>
    private async Task<SubscribeOutcome> SettleAmbiguousSubscriptionCreateAsync(
        SubscriptionEnrollment claim, SubscriptionPlan plan, Exception? cause, CancellationToken callerToken)
    {
        _logger.LogWarning(cause, "Outcome of Maxio subscription create {SubscriptionReference} is unknown; reading it back.",
            claim.SubscriptionReference);

        Subscription? found;
        try
        {
            // Independent budget: settle even if the caller has gone away.
            found = await FindSubscriptionByReferenceAsync(claim.SubscriptionReference!, CancellationToken.None);
        }
        catch (BillingException readBackFailure)
        {
            await MarkUnknownAsync(claim);
            _logger.LogError(readBackFailure, "Could not settle Maxio subscription create {SubscriptionReference}; left as Unknown for the next call to settle.",
                claim.SubscriptionReference);
            callerToken.ThrowIfCancellationRequested();
            return new SubscribeOutcome(SubscribeOutcomeKind.PendingConfirmation, null, plan.Handle);
        }

        if (found is null)
        {
            // Confirmed not created.
            await ReleaseAsync(claim);
            _logger.LogWarning("Maxio subscription create {SubscriptionReference} did not land; claim released.", claim.SubscriptionReference);
            callerToken.ThrowIfCancellationRequested();
            throw new BillingException(BillingErrorKind.ProviderUnavailable,
                "The billing provider did not complete the subscription and nothing was created. Please try again.", cause);
        }

        if (found.Id is not int subscriptionId)
        {
            await MarkUnknownAsync(claim);
            callerToken.ThrowIfCancellationRequested();
            return new SubscribeOutcome(SubscribeOutcomeKind.PendingConfirmation, null, plan.Handle);
        }

        await _claims.TryUpdateAsync(claim, e => e.Confirm(subscriptionId, found.Product?.Handle ?? plan.Handle, claim.SubscriptionReference, Now), CancellationToken.None);
        _logger.LogInformation("Maxio subscription create {SubscriptionReference} did land: subscription {SubscriptionId}.",
            claim.SubscriptionReference, subscriptionId);
        callerToken.ThrowIfCancellationRequested();
        return new SubscribeOutcome(SubscribeOutcomeKind.Created, ToSummary(found), plan.Handle);
    }

    /// <summary>
    /// Settles a Pending (abandoned) or Unknown enrollment by its subscription reference. Returns the subscription
    /// when it exists (and confirms the claim), null when Maxio confirms it was never created; throws
    /// <see cref="BillingException"/> (leaving the claim Unknown) when Maxio cannot be read.
    /// </summary>
    private async Task<Subscription?> SettleEnrollmentAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(enrollment.SubscriptionReference))
        {
            return null;
        }

        Subscription? found;
        try
        {
            found = await FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference, cancellationToken);
        }
        catch (BillingException)
        {
            if (enrollment.Status != BillingClaimStatus.Unknown)
            {
                await MarkUnknownAsync(enrollment);
            }

            throw;
        }

        if (found?.Id is int subscriptionId)
        {
            await _claims.TryUpdateAsync(enrollment,
                e => e.Confirm(subscriptionId, found.Product?.Handle ?? e.PlanHandle, e.SubscriptionReference, Now), CancellationToken.None);
            _logger.LogInformation("Settled enrollment {SubscriptionReference}: Maxio subscription {SubscriptionId} exists.",
                enrollment.SubscriptionReference, subscriptionId);
            return found;
        }

        if (found is not null)
        {
            throw new BillingException(BillingErrorKind.ProviderFailure, "The billing provider returned an incomplete subscription.");
        }

        _logger.LogInformation("Settled enrollment {SubscriptionReference}: never created at Maxio.", enrollment.SubscriptionReference);
        return null;
    }

    /// <summary>Returns the subscription with this reference, or null when Maxio reports it does not exist (404).</summary>
    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken, _settings.ReadBudgetSeconds);
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: budget.Token);
            return response.Subscription
                ?? throw new BillingException(BillingErrorKind.ProviderFailure, "The billing provider returned an empty subscription lookup.");
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
        {
            throw Translate(ex, "find subscription", cancellationToken);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // My subscriptions
    // ---------------------------------------------------------------------------------------------------------

    public async Task<MySubscriptions> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var user = await ResolveShopperAsync(userName);
        var reference = CustomerReference(user);

        var link = await _claims.FindAsync<BillingCustomerLink>(reference, cancellationToken);
        int? customerId = link is { Status: BillingClaimStatus.Confirmed } ? link.ProviderCustomerId : null;
        if (customerId is null)
        {
            customerId = await LookupCustomerAsync(reference, cancellationToken);
            if (customerId is int found)
            {
                await RecordCustomerLinkAsync(link, reference, user, found);
            }
        }

        var pending = await SettleOpenEnrollmentAsync(reference, cancellationToken);
        if (customerId is not int id)
        {
            return new MySubscriptions(Array.Empty<SubscriptionSummary>(), pending);
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(id, cancellationToken);
        var summaries = subscriptions
            .Where(s => s.Id is not null)
            .Select(ToSummary)
            .OrderByDescending(s => s.ActivatedAt)
            .ToList();
        return new MySubscriptions(summaries, pending);
    }

    /// <summary>
    /// Settles an unconfirmed enrollment on read so an Unknown outcome does not linger. Returns true when a subscribe
    /// is still awaiting confirmation.
    /// </summary>
    private async Task<bool> SettleOpenEnrollmentAsync(string reference, CancellationToken cancellationToken)
    {
        var enrollment = await _claims.FindAsync<SubscriptionEnrollment>(reference, cancellationToken);
        if (enrollment is null || enrollment.Status == BillingClaimStatus.Confirmed)
        {
            return false;
        }

        if (!enrollment.IsStale(Now, PendingTimeout))
        {
            return true; // Its owner is still working on it.
        }

        try
        {
            var settled = await SettleEnrollmentAsync(enrollment, cancellationToken);
            if (settled is null)
            {
                await ReleaseAsync(enrollment);
            }

            return false;
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Enrollment {SubscriptionReference} is still unconfirmed.", enrollment.SubscriptionReference);
            return true;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken, _settings.ReadBudgetSeconds);
        try
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: budget.Token);
            return responses.Select(r => r.Subscription).OfType<Subscription>().ToList();
        }
        catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
        {
            throw Translate(ex, "list customer subscriptions", cancellationToken);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Customer
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Ensures a Maxio customer exists for the shopper and returns its id. Idempotent: the local claim refuses a
    /// concurrent creator, and the provider-unique customer reference is looked up before any create.
    /// </summary>
    private async Task<int> EnsureCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var link = await _claims.FindAsync<BillingCustomerLink>(reference, cancellationToken);
        if (link is { Status: BillingClaimStatus.Confirmed, ProviderCustomerId: int linkedId })
        {
            return linkedId;
        }

        if (link is null)
        {
            var claim = BillingCustomerLink.Claim(reference, user.UserName!, Now);
            if (await _claims.TryAddAsync(claim, cancellationToken))
            {
                return await CreateOrAdoptCustomerAsync(claim, user, cancellationToken);
            }

            link = await _claims.FindAsync<BillingCustomerLink>(reference, cancellationToken) ?? throw InProgress();
            if (link is { Status: BillingClaimStatus.Confirmed, ProviderCustomerId: int racedId })
            {
                return racedId;
            }
        }

        // Someone else holds an unconfirmed claim. The reference is unique at Maxio, so a lookup is safe for anyone.
        var existingId = await LookupCustomerAsync(reference, cancellationToken);
        if (existingId is int found)
        {
            await _claims.TryUpdateAsync(link, l => l.Confirm(found, Now), CancellationToken.None);
            return found;
        }

        if (!link.IsStale(Now, PendingTimeout))
        {
            throw new BillingException(BillingErrorKind.Conflict,
                "Your billing account is being set up. Please retry in a moment.");
        }

        // Abandoned attempt, and Maxio confirms no such customer: take the claim over.
        if (!await _claims.TryUpdateAsync(link, l => l.Restart(Now), cancellationToken))
        {
            throw InProgress();
        }

        return await CreateOrAdoptCustomerAsync(link, user, cancellationToken);
    }

    /// <summary>The caller owns <paramref name="claim"/> in <see cref="BillingClaimStatus.Pending"/>.</summary>
    private async Task<int> CreateOrAdoptCustomerAsync(BillingCustomerLink claim, ApplicationUser user, CancellationToken cancellationToken)
    {
        int? existingId;
        try
        {
            existingId = await LookupCustomerAsync(claim.CustomerReference, cancellationToken);
        }
        catch
        {
            await ReleaseAsync(claim); // Nothing was written yet.
            throw;
        }

        if (existingId is int adopted)
        {
            await _claims.TryUpdateAsync(claim, l => l.Confirm(adopted, Now), CancellationToken.None);
            _logger.LogInformation("Linked shopper to existing Maxio customer {CustomerId} ({CustomerReference}).", adopted, claim.CustomerReference);
            return adopted;
        }

        var email = user.Email ?? user.UserName!;
        var (firstName, lastName) = DeriveNames(email);
        using var budget = Budget(cancellationToken, _settings.WriteBudgetSeconds);
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = email,
                            Reference = claim.CustomerReference,
                        },
                    },
                },
                cancellationToken: budget.Token);

            if (response.Customer.Id is int createdId)
            {
                await _claims.TryUpdateAsync(claim, l => l.Confirm(createdId, Now), CancellationToken.None);
                _logger.LogInformation("Created Maxio customer {CustomerId} ({CustomerReference}).", createdId, claim.CustomerReference);
                return createdId;
            }

            return await SettleAmbiguousCustomerCreateAsync(claim, null, cancellationToken);
        }
        catch (ApiException<CreateCustomerError> ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            var detail = ex.Error.Match(
                onCustomerErrorResponse1: body => body.Errors?.Match(
                    onCustomerError: e => e.Customer ?? string.Empty,
                    onListOfString: list => string.Join("; ", list),
                    otherwise: _ => string.Empty) ?? string.Empty,
                otherwise: _ => string.Empty);
            _logger.LogWarning("Maxio refused customer {CustomerReference}: HTTP {Status} {Errors}",
                claim.CustomerReference, (int)ex.StatusCode, detail);

            // A refusal can mean another process created this reference a moment ago (references are unique at Maxio).
            var racedId = await TryLookupCustomerQuietlyAsync(claim.CustomerReference);
            if (racedId is int raced)
            {
                await _claims.TryUpdateAsync(claim, l => l.Confirm(raced, Now), CancellationToken.None);
                return raced;
            }

            await ReleaseAsync(claim);
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new BillingException(BillingErrorKind.Rejected,
                    string.IsNullOrEmpty(detail) ? "Your billing account could not be created." : "Your billing account could not be created: " + detail, ex);
            }

            throw Translate(ex, "create customer", cancellationToken);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            await ReleaseAsync(claim);
            throw Translate(ex, "create customer", cancellationToken);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseAsync(claim);
            throw Translate(ex, "create customer", cancellationToken);
        }
        catch (Exception ex) when (IsAmbiguousWriteFailure(ex))
        {
            return await SettleAmbiguousCustomerCreateAsync(claim, ex, cancellationToken);
        }
    }

    /// <summary>The customer create may have landed: settle it by looking the reference up.</summary>
    private async Task<int> SettleAmbiguousCustomerCreateAsync(BillingCustomerLink claim, Exception? cause, CancellationToken callerToken)
    {
        _logger.LogWarning(cause, "Outcome of Maxio customer create {CustomerReference} is unknown; reading it back.", claim.CustomerReference);
        int? found;
        try
        {
            found = await LookupCustomerAsync(claim.CustomerReference, CancellationToken.None);
        }
        catch (BillingException readBackFailure)
        {
            await MarkUnknownAsync(claim);
            _logger.LogError(readBackFailure, "Could not settle Maxio customer create {CustomerReference}; left as Unknown for the next call to settle.",
                claim.CustomerReference);
            callerToken.ThrowIfCancellationRequested();
            throw new BillingException(BillingErrorKind.ProviderUnavailable,
                "Your billing account is still being confirmed. Please retry shortly.", cause);
        }

        if (found is int id)
        {
            await _claims.TryUpdateAsync(claim, l => l.Confirm(id, Now), CancellationToken.None);
            _logger.LogInformation("Maxio customer create {CustomerReference} did land: customer {CustomerId}.", claim.CustomerReference, id);
            callerToken.ThrowIfCancellationRequested();
            return id;
        }

        await ReleaseAsync(claim);
        callerToken.ThrowIfCancellationRequested();
        throw new BillingException(BillingErrorKind.ProviderUnavailable,
            "The billing provider did not complete account setup and nothing was created. Please try again.", cause);
    }

    /// <summary>Returns the Maxio customer id for the reference, or null when Maxio reports none (404).</summary>
    private async Task<int?> LookupCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken, _settings.ReadBudgetSeconds);
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: budget.Token);
            return response.Customer.Id
                ?? throw new BillingException(BillingErrorKind.ProviderFailure, "The billing provider returned a customer without an id.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // Only an explicit 404 means "no such customer" — never a parse or transport failure.
        }
        catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
        {
            throw Translate(ex, "look up customer", cancellationToken);
        }
    }

    private async Task<int?> TryLookupCustomerQuietlyAsync(string reference)
    {
        try
        {
            return await LookupCustomerAsync(reference, CancellationToken.None);
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private async Task RecordCustomerLinkAsync(BillingCustomerLink? link, string reference, ApplicationUser user, int customerId)
    {
        if (link is null)
        {
            var confirmed = BillingCustomerLink.Claim(reference, user.UserName!, Now);
            confirmed.Confirm(customerId, Now);
            await _claims.TryAddAsync(confirmed, CancellationToken.None);
        }
        else
        {
            await _claims.TryUpdateAsync(link, l => l.Confirm(customerId, Now), CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------

    private async Task<ApplicationUser> ResolveShopperAsync(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new BillingException(BillingErrorKind.UnknownShopper, "The access token does not identify a shopper.");
        }

        return await _users.FindByNameAsync(userName)
            ?? throw new BillingException(BillingErrorKind.UnknownShopper, "Your shopper account could not be found.");
    }

    /// <summary>
    /// The shopper's customer reference at Maxio. Derived from the normalized user name (unique in Identity and stable
    /// across restarts of the in-memory identity store, unlike the generated user id).
    /// </summary>
    internal static string CustomerReference(ApplicationUser user) =>
        "eshop-" + (user.NormalizedUserName ?? user.UserName ?? throw new InvalidOperationException("User has no name.")).ToLowerInvariant();

    /// <summary>eShopOnWeb accounts carry no first/last name; derive non-empty ones from the e-mail local part.</summary>
    internal static (string FirstName, string LastName) DeriveNames(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        return parts.Length switch
        {
            0 => ("eShop", "Shopper"),
            1 => (Cap(parts[0]), "Shopper"),
            _ => (Cap(parts[0]), Cap(parts[^1])),
        };
    }

    /// <summary>
    /// Live (holds the shopper on a plan, including payment-problem states) unless Maxio reports an end-of-life
    /// state. An undeclared state counts as live, so an unknown state never leads to a duplicate subscription.
    /// </summary>
    internal static bool IsLive(SubscriptionState? state) =>
        state is null ||
        !(state == SubscriptionState.Canceled || state == SubscriptionState.Expired || state == SubscriptionState.FailedToCreate ||
          state == SubscriptionState.OnHold || state == SubscriptionState.Suspended || state == SubscriptionState.TrialEnded);

    internal static SubscriptionSummary ToSummary(Subscription s) => new(
        s.Id!.Value,
        s.Product?.Handle,
        s.Product?.Name,
        s.State?.Value,
        s.ProductPriceInCents,
        s.Currency,
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CurrentPeriodEndsAt,
        s.ActivatedAt,
        s.Reference);

    private static CancellationTokenSource Budget(CancellationToken cancellationToken, int seconds)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return cts;
    }

    private async Task ReleaseAsync<TClaim>(TClaim claim) where TClaim : BillingClaim
    {
        if (!await _claims.TryRemoveAsync(claim, CancellationToken.None))
        {
            _logger.LogWarning("Billing claim was changed by another caller before it could be released.");
        }
    }

    private async Task MarkUnknownAsync(BillingClaim claim)
    {
        var updated = claim switch
        {
            SubscriptionEnrollment e => await _claims.TryUpdateAsync(e, x => x.MarkUnknown(Now), CancellationToken.None),
            BillingCustomerLink l => await _claims.TryUpdateAsync(l, x => x.MarkUnknown(Now), CancellationToken.None),
            _ => false,
        };
        if (!updated)
        {
            _logger.LogWarning("Billing claim was changed by another caller before it could be marked Unknown.");
        }
    }

    private static BillingException InProgress() => new(BillingErrorKind.Conflict,
        "A billing request for your account is already in progress. Please retry in a moment.");

    /// <summary>A failure from the provider call (or our own budget expiring) — not the caller's own cancellation.</summary>
    private static bool IsProviderFailure(Exception ex, CancellationToken callerToken) =>
        ex is SdkException || (ex is OperationCanceledException && !callerToken.IsCancellationRequested);

    /// <summary>
    /// A write failure after which Maxio may still have acted: no usable answer (connection lost, timeout, budget or
    /// caller cancellation), a provider 5xx, or a 2xx/5xx body we could not read.
    /// </summary>
    private static bool IsAmbiguousWriteFailure(Exception ex) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        OperationCanceledException => true,
        ApiException api => (int)api.StatusCode >= 500 || (int)api.StatusCode < 400,
        _ => false,
    };

    /// <summary>
    /// The single mapping from SDK failure to caller-facing <see cref="BillingException"/>. Credentials, quota and
    /// provider faults are ours, not the caller's, so they surface as 5xx; messages never echo SDK text.
    /// </summary>
    private BillingException Translate(Exception ex, string operation, CancellationToken callerToken)
    {
        switch (ex)
        {
            case OperationCanceledException when !callerToken.IsCancellationRequested:
            case SdkTimeoutException:
                _logger.LogWarning(ex, "Maxio {Operation} did not complete within its time budget.", operation);
                return new BillingException(BillingErrorKind.ProviderTimeout, "The billing provider did not respond in time. Please try again.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Operation} failed: credentials are not configured.", operation);
                return new BillingException(BillingErrorKind.ProviderFailure, "Billing is temporarily unavailable.", ex);
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status}, expected {TargetType}).",
                    operation, (int)rde.StatusCode, rde.TargetType.Name);
                return new BillingException(BillingErrorKind.ProviderFailure, "The billing provider returned an unexpected response.", ex);
            case ApiException api when api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                _logger.LogError("Maxio {Operation} was refused with HTTP {Status}: check Maxio:ApiKey and Maxio:Subdomain.", operation, (int)api.StatusCode);
                return new BillingException(BillingErrorKind.ProviderFailure, "Billing is temporarily unavailable.", ex);
            case ApiException api when api.StatusCode == HttpStatusCode.TooManyRequests:
                _logger.LogWarning("Maxio {Operation} was throttled (HTTP 429).", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable, "Billing is busy. Please try again shortly.", ex);
            case ApiException api when (int)api.StatusCode >= 500:
                _logger.LogWarning("Maxio {Operation} failed with HTTP {Status}.", operation, (int)api.StatusCode);
                return new BillingException(BillingErrorKind.ProviderUnavailable, "The billing provider is unavailable. Please try again shortly.", ex);
            case ApiException api:
                _logger.LogError("Maxio {Operation} was rejected with HTTP {Status}.", operation, (int)api.StatusCode);
                return new BillingException(BillingErrorKind.ProviderFailure, "The billing provider rejected the request.", ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Maxio {Operation} could not reach the provider.", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable, "The billing provider could not be reached. Please try again shortly.", ex);
            default:
                _logger.LogError(ex, "Maxio {Operation} failed unexpectedly.", operation);
                return new BillingException(BillingErrorKind.ProviderFailure, "Billing failed unexpectedly.", ex);
        }
    }
}
