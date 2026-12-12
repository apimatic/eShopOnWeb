using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Maxio = MaxioAdvancedBilling;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface ISubscriptionBillingService
{
    /// <summary>The plans offered: the non-archived products of the configured Maxio product family.</summary>
    Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    /// <summary>Ensures a Maxio customer for the user and enrolls them in the plan — at most once per (user, plan).</summary>
    Task<SubscribeOutcome> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken);

    /// <summary>The user's subscriptions in the configured product family, read live from Maxio.</summary>
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken);
}

/// <summary>
/// The one class that fronts the Maxio SDK. Every SDK failure is translated here into a
/// <see cref="BillingException"/>; every call runs under a total time budget; both writes are guarded by a
/// claim row in <see cref="CatalogContext"/> (claim → SDK call → record) and settle unknown outcomes by
/// re-reading Maxio by reference.
/// </summary>
public class SubscriptionBillingService : ISubscriptionBillingService
{
    // Total budget per inbound request (the per-attempt bound is MaxioServiceCollectionExtensions.AttemptTimeout).
    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(45);
    // Settling an unknown write runs on its own token: the request budget may be what expired.
    public static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(15);
    // A claim younger than this is "in progress". Covers Maxio's own processing window for a slow write.
    public static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);

    public const int PlanPageSize = 200;   // the documented maximum per_page
    public const int PlanPageCap = 10;     // 2,000 products; beyond that the catalog is reported Truncated
    private static readonly TimeSpan PlanCacheDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan InProgressRetryAfter = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UnknownRetryAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UnavailableRetryAfter = TimeSpan.FromSeconds(30);

    // Writes are sent at most once per claim: no SDK resend (not even on 408/425/429/503).
    private static readonly Maxio.Core.RequestOptions WriteOnce = new() { MaxRetries = 0 };

    private readonly Maxio.MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _clock;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        Maxio.MaxioAdvancedBillingClient maxio,
        CatalogContext db,
        UserManager<ApplicationUser> userManager,
        IMemoryCache cache,
        TimeProvider clock,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxio = maxio;
        _db = db;
        _userManager = userManager;
        _cache = cache;
        _clock = clock;
        _settings = settings.Value;
        _logger = logger;
    }

    private string FamilyHandle => _settings.ProductFamilyHandle.Trim();

    // ------------------------------------------------------------------ plans

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio:plans:{FamilyHandle}";
        if (_cache.TryGetValue(cacheKey, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        using var budget = Budget(cancellationToken, ReadBudget);
        var plans = new List<SubscriptionPlanDto>();
        var reachedEnd = false;

        for (var page = 1; page <= PlanPageCap; page++)
        {
            IReadOnlyList<Maxio.Models.ProductResponse> products;
            try
            {
                products = await _maxio.ProductFamilies.ListProductsForProductFamily(
                    new Maxio.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        // Rule: a handle must be sent with the "handle:" prefix.
                        ProductFamilyId = "handle:" + FamilyHandle,
                        Page = page,
                        PerPage = PlanPageSize,
                    },
                    cancellationToken: budget.Token);
            }
            catch (Maxio.Core.Exceptions.ApiException<Maxio.Errors.ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: message =>
                    {
                        _logger.LogError(ex, "Maxio product family configured as Maxio:ProductFamilyHandle was not found ({Status}).", (int)ex.StatusCode);
                        return new BillingException(BillingFailure.ProviderFault, "Subscription plans are not available right now.", ex, ex.StatusCode);
                    },
                    otherwise: raw => FromProviderStatus(ex, "list subscription plans"));
            }
            catch (Exception ex) when (IsSdkOrBudgetFailure(ex, cancellationToken))
            {
                throw TranslateReadFailure(ex, "list subscription plans");
            }

            foreach (var product in products.Select(p => p.Product))
            {
                if (product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }
                plans.Add(MapPlan(product));
            }

            if (products.Count < PlanPageSize)
            {
                reachedEnd = true;
                break;
            }
        }

        var catalog = new PlanCatalog(plans, Truncated: !reachedEnd);
        if (catalog.Truncated)
        {
            _logger.LogWarning("Maxio plan list stopped at the {PageCap}-page cap; the plans response is marked Truncated.", PlanPageCap);
        }
        else
        {
            _cache.Set(cacheKey, catalog, PlanCacheDuration);
        }
        return catalog;
    }

    // ------------------------------------------------------------------ subscribe

    public async Task<SubscribeOutcome> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailure.InvalidRequest, "planHandle is required.");
        }

        // Cross-operation invariant: the handle must be one the configured family offers (exact match).
        var catalog = await GetPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw catalog.Truncated
                ? new BillingException(BillingFailure.Unavailable, "The plan could not be verified right now. Please try again.", retryAfter: UnavailableRetryAfter)
                : new BillingException(BillingFailure.InvalidRequest, $"'{planHandle}' is not an available subscription plan.");
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new BillingException(BillingFailure.UnknownUser, "The signed-in user no longer exists.");
        }

        using var budget = Budget(cancellationToken, SubscribeBudget);
        // Decided before anything is written: no card is collected here, so the balance must be invoiced.
        var collectionMethod = await GetInvoiceCollectionMethodAsync(budget.Token, cancellationToken);
        var customerId = await EnsureCustomerAsync(user, userName, budget.Token, cancellationToken);
        var familyPlanHandles = catalog.Plans.Select(p => p.Handle).ToHashSet(StringComparer.Ordinal);
        return await EnrollAsync(userName, customerId, plan, familyPlanHandles, collectionMethod, budget.Token, cancellationToken);
    }

    /// <summary>
    /// The non-automatic collection method valid for this Maxio site (rules createSubscription.1/6/19): this flow
    /// collects no payment method, so the signup balance is invoiced instead of charged to a card.
    /// Relationship Invoicing sites take <c>remittance</c>; statement-based sites take <c>invoice</c>.
    /// </summary>
    private async Task<Maxio.Models.Enums.CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken token, CancellationToken callerToken)
    {
        const string cacheKey = "maxio:site:collection-method";
        if (_cache.TryGetValue(cacheKey, out Maxio.Models.Enums.CollectionMethod? cached) && cached is not null)
        {
            return cached;
        }

        Maxio.Models.Site site;
        try
        {
            site = (await _maxio.Sites.ReadSite(cancellationToken: token)).Site;
        }
        catch (Exception ex) when (IsSdkOrBudgetFailure(ex, callerToken))
        {
            throw TranslateReadFailure(ex, "read the billing site");
        }

        Maxio.Models.Enums.CollectionMethod method;
        switch (site.RelationshipInvoicingEnabled)
        {
            case true:
                method = Maxio.Models.Enums.CollectionMethod.Remittance;
                break;
            case false:
                method = Maxio.Models.Enums.CollectionMethod.Invoice;
                break;
            default:
                // A null flag is "unknown", not false: never guess the site's architecture.
                _logger.LogWarning("Maxio did not report whether the site uses Relationship Invoicing; subscription signup is unavailable.");
                throw new BillingException(BillingFailure.Unavailable, "Subscriptions cannot be created right now. Please try again later.", retryAfter: UnavailableRetryAfter);
        }

        _cache.Set(cacheKey, method, SiteCacheDuration);
        return method;
    }

    /// <summary>Claim → ReadCustomerByReference → CreateCustomer → record. Returns the Maxio customer id.</summary>
    private async Task<int> EnsureCustomerAsync(ApplicationUser user, string userName, CancellationToken token, CancellationToken callerToken)
    {
        var reference = CustomerReference(userName);
        var now = _clock.GetUtcNow();

        // 1. Claim. The primary key (user name) refuses a second concurrent claim.
        var link = new BillingCustomerLink(userName, reference, now);
        var freshClaim = await TryInsertClaimAsync(link, () => _db.BillingCustomerLinks.AnyAsync(l => l.UserName == userName));
        if (!freshClaim)
        {
            link = await _db.BillingCustomerLinks.SingleAsync(l => l.UserName == userName, token);
            if (link.State == BillingClaimState.Completed && link.ExternalCustomerId is int knownId)
            {
                return knownId;
            }

            var expired = link.IsLeaseExpired(now, ClaimLease);
            if (link.State == BillingClaimState.Pending && !expired)
            {
                throw InProgress();
            }

            if (link.State == BillingClaimState.Unknown)
            {
                // A previous create may have landed: re-read before anything else.
                var settled = await LookupCustomerIdAsync(reference, token, callerToken);
                if (settled is int settledId)
                {
                    link.MarkLinked(settledId, _clock.GetUtcNow());
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return settledId;
                }
                if (!expired)
                {
                    throw OutcomeUnknown();
                }
            }

            // Take over the stale claim; the concurrency token makes exactly one taker win.
            link.Reclaim(now);
            await SaveReclaimAsync();
        }

        // 2. Maxio may already know this user (e.g. the local store was reset): look up by reference.
        int? existingId;
        try
        {
            existingId = await LookupCustomerIdAsync(reference, token, callerToken);
        }
        catch
        {
            await ReleaseOrMarkUnknownAsync(link, freshClaim);
            throw;
        }
        if (existingId is int foundId)
        {
            link.MarkLinked(foundId, _clock.GetUtcNow());
            await _db.SaveChangesAsync(CancellationToken.None);
            return foundId;
        }

        // 3. Create, sent at most once.
        var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email!;
        var (firstName, lastName) = DeriveNames(email);
        try
        {
            var response = await _maxio.Customers.CreateCustomer(
                new Maxio.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new Maxio.Models.CreateCustomerRequest
                    {
                        Customer = new Maxio.Models.CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = email,
                            Reference = reference,
                        },
                    },
                },
                WriteOnce,
                token);

            if (response.Customer.Id is int createdId)
            {
                link.MarkLinked(createdId, _clock.GetUtcNow());
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Created Maxio customer {CustomerId} for reference {CustomerReference}.", createdId, reference);
                return createdId;
            }
            _logger.LogWarning("Maxio CreateCustomer succeeded without a customer id; settling by reference {CustomerReference}.", reference);
            return await SettleCustomerAsync(link, callerToken);
        }
        catch (Maxio.Core.Exceptions.ApiException<Maxio.Errors.CreateCustomerError> ex)
        {
            var errorCount = ex.Error.Match(
                onCustomerErrorResponse1: body => CountCustomerErrors(body),
                otherwise: raw => 0);
            // Bodies are not logged: customer validation messages can echo the e-mail address.
            _logger.LogWarning("Maxio CreateCustomer refused with {Status} ({ErrorCount} validation messages) for reference {CustomerReference}.",
                (int)ex.StatusCode, errorCount, reference);
            return await HandleRefusedWriteAsync(ex.StatusCode, ex,
                settle: () => SettleCustomerAsync(link, callerToken),
                release: () => ReleaseClaimAsync(link),
                rejectedMessage: "The billing system could not create a billing account for this user. Check the account's e-mail address.",
                details: null);
        }
        catch (Maxio.Core.Exceptions.ApiException ex) when (ex is not Maxio.Core.Exceptions.ResponseDeserializationException)
        {
            _logger.LogWarning("Maxio CreateCustomer failed with {Status} for reference {CustomerReference}.", (int)ex.StatusCode, reference);
            return await HandleRefusedWriteAsync(ex.StatusCode, ex,
                settle: () => SettleCustomerAsync(link, callerToken),
                release: () => ReleaseClaimAsync(link),
                rejectedMessage: "The billing system could not create a billing account for this user.",
                details: null);
        }
        catch (Maxio.Core.Exceptions.ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
        {
            _logger.LogWarning(ex, "Maxio CreateCustomer returned an unreadable success body; settling by reference {CustomerReference}.", reference);
            return await SettleCustomerAsync(link, callerToken);
        }
        catch (Maxio.Core.Exceptions.ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateCustomer returned an unreadable {Status} body for reference {CustomerReference}.", (int)ex.StatusCode, reference);
            return await HandleRefusedWriteAsync(ex.StatusCode, ex,
                settle: () => SettleCustomerAsync(link, callerToken),
                release: () => ReleaseClaimAsync(link),
                rejectedMessage: "The billing system could not create a billing account for this user.",
                details: null);
        }
        catch (Maxio.Core.Exceptions.AuthSchemeException ex)
        {
            await ReleaseClaimAsync(link);
            _logger.LogError(ex, "Maxio credentials could not be applied.");
            throw new BillingException(BillingFailure.ProviderFault, "The billing system is not available right now.", ex);
        }
        catch (Exception ex) when (ex is Maxio.Core.Exceptions.SdkConnectionException or OperationCanceledException)
        {
            // The write may have landed: settle by reference instead of reporting a failure.
            _logger.LogWarning(ex, "Maxio CreateCustomer outcome unknown ({Failure}); settling by reference {CustomerReference}.", ex.GetType().Name, reference);
            var id = await SettleCustomerAsync(link, callerToken);
            callerToken.ThrowIfCancellationRequested();
            return id;
        }
    }

    /// <summary>
    /// Claim → reconcile (ListCustomerSubscriptions) → CreateSubscription → record. A shopper holds at most one live
    /// plan per product family: the claim is keyed on (user, family), so a double-submit and two different plans
    /// requested at once are both refused by the store.
    /// </summary>
    private async Task<SubscribeOutcome> EnrollAsync(
        string userName, int customerId, SubscriptionPlanDto plan, IReadOnlyCollection<string> familyPlanHandles,
        Maxio.Models.Enums.CollectionMethod collectionMethod, CancellationToken token, CancellationToken callerToken)
    {
        var now = _clock.GetUtcNow();
        var claimKey = SubscriptionClaim.BuildKey(userName, FamilyHandle);

        // 1. Claim. The primary key (user|family) refuses a second concurrent enrollment.
        var claim = new SubscriptionClaim(userName, FamilyHandle, plan.Handle, NewSubscriptionReference(), now);
        var freshClaim = await TryInsertClaimAsync(claim, () => _db.SubscriptionClaims.AnyAsync(c => c.ClaimKey == claimKey));
        if (!freshClaim)
        {
            claim = await _db.SubscriptionClaims.SingleAsync(c => c.ClaimKey == claimKey, token);
            var expired = claim.IsLeaseExpired(now, ClaimLease);

            switch (claim.State)
            {
                case BillingClaimState.Completed:
                {
                    var current = await FindCustomerSubscriptionAsync(customerId, s => s.Id == claim.ExternalSubscriptionId, token, callerToken);
                    if (current is not null && IsLive(current.State))
                    {
                        return ExistingMembership(current, plan, createdNow: false);
                    }
                    // The earlier subscription has ended (or is gone): this is a new enrollment with a new reference.
                    claim.Reclaim(now, plan.Handle, NewSubscriptionReference());
                    await SaveReclaimAsync();
                    break;
                }
                case BillingClaimState.Pending when !expired:
                    throw InProgress();
                case BillingClaimState.Unknown:
                {
                    var settled = await FindSubscriptionByReferenceAsync(claim.Reference, token, callerToken);
                    if (settled?.Id is int settledId)
                    {
                        claim.MarkCreated(settledId, settled.Product?.Handle ?? claim.PlanHandle, _clock.GetUtcNow());
                        await _db.SaveChangesAsync(CancellationToken.None);
                        return ExistingMembership(settled, plan, createdNow: true);
                    }
                    if (!expired)
                    {
                        throw OutcomeUnknown();
                    }
                    // Still absent after the lease: re-send with the SAME reference.
                    claim.Reclaim(now, plan.Handle);
                    await SaveReclaimAsync();
                    break;
                }
                default:
                    // Pending past its lease: the request that held it died. Take over, keeping the reference.
                    claim.Reclaim(now, plan.Handle);
                    await SaveReclaimAsync();
                    break;
            }
        }

        // 2. Reconcile: Maxio may already hold a live plan of this family for the customer (e.g. the local store was reset).
        Maxio.Models.Subscription? existing;
        try
        {
            var liveInFamily = (await ListCustomerSubscriptionsAsync(customerId, token, callerToken))
                .Where(s => s.Product?.Handle is string handle && familyPlanHandles.Contains(handle) && IsLive(s.State))
                .ToList();
            // Prefer the requested plan when the customer already has it (several may be live from before this rule).
            existing = liveInFamily.FirstOrDefault(s => string.Equals(s.Product!.Handle, plan.Handle, StringComparison.Ordinal))
                       ?? liveInFamily.FirstOrDefault();
        }
        catch
        {
            await ReleaseOrMarkUnknownAsync(claim, freshClaim);
            throw;
        }
        if (existing?.Id is int existingId)
        {
            claim.MarkCreated(existingId, existing.Product!.Handle!, _clock.GetUtcNow());
            await _db.SaveChangesAsync(CancellationToken.None);
            return ExistingMembership(existing, plan, createdNow: false);
        }

        // 3. Create, sent at most once.
        try
        {
            var response = await _maxio.Subscriptions.CreateSubscription(
                new Maxio.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new Maxio.Models.CreateSubscriptionRequest
                    {
                        Subscription = new Maxio.Models.CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            Reference = claim.Reference,
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                WriteOnce,
                token);

            if (response.Subscription?.Id is int createdId)
            {
                claim.MarkCreated(createdId, plan.Handle, _clock.GetUtcNow());
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {PlanHandle} for customer {CustomerId} (reference {SubscriptionReference}, state {State}).",
                    createdId, plan.Handle, customerId, claim.Reference, response.Subscription.State?.Value);
                return new SubscribeOutcome(MapSubscription(response.Subscription), Created: true);
            }
            _logger.LogWarning("Maxio CreateSubscription succeeded without a subscription; settling by reference {SubscriptionReference}.", claim.Reference);
            return await SettleSubscriptionAsync(claim, callerToken);
        }
        catch (Maxio.Core.Exceptions.ApiException<Maxio.Errors.CreateSubscriptionError> ex)
        {
            var details = ex.Error.Match(
                onErrorListResponse1: body => body.Errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToList(),
                otherwise: raw => new List<string>());
            _logger.LogWarning("Maxio CreateSubscription to {PlanHandle} refused with {Status}: {Errors} (reference {SubscriptionReference}).",
                plan.Handle, (int)ex.StatusCode, string.Join(" | ", details), claim.Reference);
            return await HandleRefusedWriteAsync(ex.StatusCode, ex,
                settle: () => SettleSubscriptionAsync(claim, callerToken),
                release: () => ReleaseClaimAsync(claim),
                rejectedMessage: "The billing system refused the subscription.",
                details: details);
        }
        catch (Maxio.Core.Exceptions.ApiException ex) when (ex is not Maxio.Core.Exceptions.ResponseDeserializationException)
        {
            _logger.LogWarning("Maxio CreateSubscription failed with {Status} (reference {SubscriptionReference}).", (int)ex.StatusCode, claim.Reference);
            return await HandleRefusedWriteAsync(ex.StatusCode, ex,
                settle: () => SettleSubscriptionAsync(claim, callerToken),
                release: () => ReleaseClaimAsync(claim),
                rejectedMessage: "The billing system refused the subscription.",
                details: null);
        }
        catch (Maxio.Core.Exceptions.ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
        {
            _logger.LogWarning(ex, "Maxio CreateSubscription returned an unreadable success body; settling by reference {SubscriptionReference}.", claim.Reference);
            return await SettleSubscriptionAsync(claim, callerToken);
        }
        catch (Maxio.Core.Exceptions.ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateSubscription returned an unreadable {Status} body (reference {SubscriptionReference}).", (int)ex.StatusCode, claim.Reference);
            return await HandleRefusedWriteAsync(ex.StatusCode, ex,
                settle: () => SettleSubscriptionAsync(claim, callerToken),
                release: () => ReleaseClaimAsync(claim),
                rejectedMessage: "The billing system refused the subscription.",
                details: null);
        }
        catch (Maxio.Core.Exceptions.AuthSchemeException ex)
        {
            await ReleaseClaimAsync(claim);
            _logger.LogError(ex, "Maxio credentials could not be applied.");
            throw new BillingException(BillingFailure.ProviderFault, "The billing system is not available right now.", ex);
        }
        catch (Exception ex) when (ex is Maxio.Core.Exceptions.SdkConnectionException or OperationCanceledException)
        {
            // The write may have landed: settle by reference instead of reporting a failure.
            _logger.LogWarning(ex, "Maxio CreateSubscription outcome unknown ({Failure}); settling by reference {SubscriptionReference}.", ex.GetType().Name, claim.Reference);
            var outcome = await SettleSubscriptionAsync(claim, callerToken);
            callerToken.ThrowIfCancellationRequested();
            return outcome;
        }
    }

    // ------------------------------------------------------------------ my subscriptions

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        using var budget = Budget(cancellationToken, ReadBudget);

        var link = await _db.BillingCustomerLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.UserName == userName, budget.Token);
        var customerId = link is { State: BillingClaimState.Completed, ExternalCustomerId: int linkedId }
            ? linkedId
            // No local link (new user, or the in-memory store was reset): ask Maxio by the deterministic reference.
            : await LookupCustomerIdAsync(CustomerReference(userName), budget.Token, cancellationToken);
        if (customerId is not int id)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(id, budget.Token, cancellationToken);
        return subscriptions
            .Where(BelongsToConfiguredFamily)
            .OrderByDescending(s => s.CreatedAt)
            .Select(MapSubscription)
            .ToList();
    }

    // ------------------------------------------------------------------ reads (GET: SDK retries apply)

    /// <summary>ReadCustomerByReference. Returns null only on a 404 — never on any other failure.</summary>
    private async Task<int?> LookupCustomerIdAsync(string reference, CancellationToken token, CancellationToken callerToken)
    {
        try
        {
            var response = await _maxio.Customers.ReadCustomerByReference(
                new Maxio.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token);
            if (response.Customer.Id is int id)
            {
                return id;
            }
            throw new BillingException(BillingFailure.ProviderFault, "The billing system returned an incomplete customer record.");
        }
        catch (Maxio.Core.Exceptions.ApiException<Maxio.Core.ErrorResponse.RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (IsSdkOrBudgetFailure(ex, callerToken))
        {
            throw TranslateReadFailure(ex, "look up the billing customer");
        }
    }

    private async Task<IReadOnlyList<Maxio.Models.Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken token, CancellationToken callerToken)
    {
        try
        {
            var responses = await _maxio.Customers.ListCustomerSubscriptions(
                new Maxio.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token);
            return responses
                .Select(r => r.Subscription)
                .Where(s => s is not null)
                .Select(s => s!)
                .ToList();
        }
        catch (Exception ex) when (IsSdkOrBudgetFailure(ex, callerToken))
        {
            throw TranslateReadFailure(ex, "list subscriptions");
        }
    }

    private async Task<Maxio.Models.Subscription?> FindCustomerSubscriptionAsync(
        int customerId, Func<Maxio.Models.Subscription, bool> predicate, CancellationToken token, CancellationToken callerToken)
    {
        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, token, callerToken);
        return subscriptions.FirstOrDefault(predicate);
    }

    /// <summary>FindSubscription by our reference. Returns null only on its documented 404.</summary>
    private async Task<Maxio.Models.Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken token, CancellationToken callerToken)
    {
        try
        {
            var response = await _maxio.Subscriptions.FindSubscription(
                new Maxio.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                cancellationToken: token);
            return response.Subscription;
        }
        catch (Maxio.Core.Exceptions.ApiException<Maxio.Errors.FindSubscriptionError> ex)
        {
            var notFound = ex.Error.Match(onNoContent: _ => true, otherwise: _ => false);
            if (notFound)
            {
                return null;
            }
            throw FromProviderStatus(ex, "look up the subscription");
        }
        catch (Exception ex) when (IsSdkOrBudgetFailure(ex, callerToken))
        {
            throw TranslateReadFailure(ex, "look up the subscription");
        }
    }

    // ------------------------------------------------------------------ settling unknown write outcomes

    private async Task<int> SettleCustomerAsync(BillingCustomerLink link, CancellationToken callerToken)
    {
        using var settle = new CancellationTokenSource(SettleBudget);
        try
        {
            var id = await LookupCustomerIdAsync(link.CustomerReference, settle.Token, CancellationToken.None);
            if (id is int found)
            {
                link.MarkLinked(found, _clock.GetUtcNow());
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Settled unknown CreateCustomer: customer {CustomerId} exists for reference {CustomerReference}.", found, link.CustomerReference);
                return found;
            }
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Could not settle CreateCustomer for reference {CustomerReference}; recorded as unknown.", link.CustomerReference);
        }

        link.MarkUnknown(_clock.GetUtcNow());
        await _db.SaveChangesAsync(CancellationToken.None);
        callerToken.ThrowIfCancellationRequested();
        throw OutcomeUnknown();
    }

    private async Task<SubscribeOutcome> SettleSubscriptionAsync(SubscriptionClaim claim, CancellationToken callerToken)
    {
        using var settle = new CancellationTokenSource(SettleBudget);
        try
        {
            var found = await FindSubscriptionByReferenceAsync(claim.Reference, settle.Token, CancellationToken.None);
            if (found?.Id is int id)
            {
                claim.MarkCreated(id, found.Product?.Handle ?? claim.PlanHandle, _clock.GetUtcNow());
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Settled unknown CreateSubscription: subscription {SubscriptionId} exists for reference {SubscriptionReference}.", id, claim.Reference);
                return new SubscribeOutcome(MapSubscription(found), Created: true);
            }
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Could not settle CreateSubscription for reference {SubscriptionReference}; recorded as unknown.", claim.Reference);
        }

        claim.MarkUnknown(_clock.GetUtcNow());
        await _db.SaveChangesAsync(CancellationToken.None);
        callerToken.ThrowIfCancellationRequested();
        throw OutcomeUnknown();
    }

    /// <summary>
    /// A write answered with an error status. 408/425/429/503 say Maxio did not act; a 5xx may have acted;
    /// a 4xx is a refusal, but a duplicate-reference refusal is indistinguishable from "already exists",
    /// so a 4xx is settled by re-reading before the claim is released.
    /// </summary>
    private async Task<T> HandleRefusedWriteAsync<T>(
        HttpStatusCode status, Exception ex, Func<Task<T>> settle, Func<Task> release, string rejectedMessage, IReadOnlyList<string>? details)
    {
        var code = (int)status;
        if (code is 408 or 425 or 429 or 503)
        {
            await release();
            throw new BillingException(BillingFailure.Unavailable, "The billing system is busy. Please try again shortly.", ex, status, retryAfter: UnavailableRetryAfter);
        }
        if (code >= 500)
        {
            return await settle();
        }

        // 4xx: did an earlier attempt already create it? (Settle records the id if so.)
        try
        {
            return await settle();
        }
        catch (BillingException settleEx) when (settleEx.Failure == BillingFailure.OutcomeUnknown)
        {
            // Not found: the refusal stands. Free the claim so the user can retry after fixing the cause.
            await release();
        }

        if (code is 401 or 403)
        {
            _logger.LogError("Maxio refused our credentials ({Status}). Check Maxio:ApiKey / Maxio:Subdomain.", code);
            throw new BillingException(BillingFailure.ProviderFault, "The billing system is not available right now.", ex, status);
        }
        if (code == 404)
        {
            throw new BillingException(BillingFailure.ProviderFault, "The billing system is not available right now.", ex, status);
        }
        throw new BillingException(BillingFailure.Rejected, rejectedMessage, ex, status, details);
    }

    // ------------------------------------------------------------------ claims

    /// <summary>
    /// Inserts a claim row. Returns false when the store refuses it because the key is already taken
    /// (SQL Server: DbUpdateException; EF in-memory: ArgumentException). Anything else is rethrown.
    /// </summary>
    private async Task<bool> TryInsertClaimAsync<TClaim>(TClaim claim, Func<Task<bool>> existsAlready) where TClaim : class
    {
        // Fast path for the common repeat request (avoids a failed insert, which EF logs as an error). This read is
        // NOT the guard: two racing requests both pass it, and the primary key below refuses the second one.
        if (await existsAlready())
        {
            return false;
        }

        _db.Add(claim);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await existsAlready())
            {
                return false;
            }
            ExceptionDispatchInfo.Capture(ex).Throw();
            throw; // unreachable
        }
    }

    private async Task SaveReclaimAsync()
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request took the stale claim first.
            throw InProgress();
        }
    }

    private async Task ReleaseClaimAsync(object claim)
    {
        try
        {
            _db.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release a billing claim; it will expire after {Lease}.", ClaimLease);
        }
    }

    /// <summary>A failure before anything was sent: free a fresh claim; a taken-over claim keeps its uncertainty.</summary>
    private async Task ReleaseOrMarkUnknownAsync(object claim, bool freshClaim)
    {
        if (freshClaim)
        {
            await ReleaseClaimAsync(claim);
            return;
        }
        switch (claim)
        {
            case BillingCustomerLink link: link.MarkUnknown(_clock.GetUtcNow()); break;
            case SubscriptionClaim sub: sub.MarkUnknown(_clock.GetUtcNow()); break;
        }
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ------------------------------------------------------------------ failure translation (reads)

    private static bool IsSdkOrBudgetFailure(Exception ex, CancellationToken callerToken) =>
        ex is Maxio.Core.Exceptions.SdkException
        // Our own budget expiring (not the caller going away) surfaces as OperationCanceledException.
        || (ex is OperationCanceledException && !callerToken.IsCancellationRequested);

    private BillingException TranslateReadFailure(Exception ex, string operation)
    {
        switch (ex)
        {
            case Maxio.Core.Exceptions.ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio returned an unreadable response ({Status}) to {Operation}.", (int)rde.StatusCode, operation);
                return new BillingException(BillingFailure.ProviderFault, "The billing system returned a response that could not be processed.", ex, rde.StatusCode);
            case Maxio.Core.Exceptions.ApiException api:
                return FromProviderStatus(api, operation);
            case Maxio.Core.Exceptions.SdkTimeoutException timeout:
                _logger.LogWarning(timeout, "Maxio did not answer within {Timeout} to {Operation}.", timeout.Timeout, operation);
                return new BillingException(BillingFailure.Unavailable, "The billing system did not respond in time. Please try again.", ex, retryAfter: UnavailableRetryAfter);
            case Maxio.Core.Exceptions.SdkConnectionException:
                _logger.LogWarning(ex, "Maxio was unreachable to {Operation}.", operation);
                return new BillingException(BillingFailure.Unavailable, "The billing system is unreachable. Please try again.", ex, retryAfter: UnavailableRetryAfter);
            case Maxio.Core.Exceptions.AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials could not be applied to {Operation}.", operation);
                return new BillingException(BillingFailure.ProviderFault, "The billing system is not available right now.", ex);
            case OperationCanceledException:
                _logger.LogWarning("The time budget ran out while trying to {Operation}.", operation);
                return new BillingException(BillingFailure.Unavailable, "The billing system did not respond in time. Please try again.", ex, retryAfter: UnavailableRetryAfter);
            default:
                _logger.LogError(ex, "Unexpected Maxio failure to {Operation}.", operation);
                return new BillingException(BillingFailure.ProviderFault, "The billing system is not available right now.", ex);
        }
    }

    /// <summary>Maps a status Maxio answered a read with. Our credentials/quota are never the caller's fault.</summary>
    private BillingException FromProviderStatus(Maxio.Core.Exceptions.ApiException ex, string operation)
    {
        var code = (int)ex.StatusCode;
        if (code is 408 or 425 or 429 || code >= 500)
        {
            _logger.LogWarning("Maxio answered {Status} to {Operation}.", code, operation);
            return new BillingException(BillingFailure.Unavailable, "The billing system is busy or unavailable. Please try again shortly.", ex, ex.StatusCode, retryAfter: UnavailableRetryAfter);
        }
        _logger.LogError("Maxio answered {Status} to {Operation}. Check Maxio:ApiKey, Maxio:Subdomain/BaseUrl and Maxio:ProductFamilyHandle.", code, operation);
        return new BillingException(BillingFailure.ProviderFault, "The billing system is not available right now.", ex, ex.StatusCode);
    }

    // ------------------------------------------------------------------ helpers

    private static CancellationTokenSource Budget(CancellationToken callerToken, TimeSpan budget)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(budget);
        return cts;
    }

    /// <summary>The shopper already holds a live plan of this family: the same plan is returned, another plan is a conflict.</summary>
    private static SubscribeOutcome ExistingMembership(Maxio.Models.Subscription current, SubscriptionPlanDto requested, bool createdNow)
    {
        if (string.Equals(current.Product?.Handle, requested.Handle, StringComparison.Ordinal))
        {
            return new SubscribeOutcome(MapSubscription(current), Created: createdNow);
        }
        var currentPlan = current.Product?.Name ?? current.Product?.Handle ?? "another";
        throw new BillingException(BillingFailure.Conflict,
            $"You already have an active subscription to the '{currentPlan}' plan. Changing plans is not supported.");
    }

    private static BillingException InProgress() =>
        new(BillingFailure.InProgress, "A subscription request for this account is already being processed.", retryAfter: InProgressRetryAfter);

    private static BillingException OutcomeUnknown() =>
        new(BillingFailure.OutcomeUnknown,
            "The subscription request could not be confirmed yet. It is safe to retry: it will not be applied twice.",
            retryAfter: UnknownRetryAfter);

    private static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and < 300;

    /// <summary>
    /// Deterministic, stable Maxio customer reference for an eShopOnWeb user. Derived from the user name (stable,
    /// unlike the identity row id, which an in-memory store regenerates), hashed so no e-mail appears in URLs/logs.
    /// </summary>
    public static string CustomerReference(string userName)
    {
        var normalized = userName.Trim().ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private static string NewSubscriptionReference() => "eshop-sub-" + Guid.NewGuid().ToString("N");

    /// <summary>eShopOnWeb accounts carry only an e-mail; Maxio requires a first and last name.</summary>
    internal static (string FirstName, string LastName) DeriveNames(string email)
    {
        var local = email.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(local) ? "eShop" : local;
        return (first.Length > 255 ? first[..255] : first, "eShopOnWeb Customer");
    }

    private static int CountCustomerErrors(Maxio.Models.CustomerErrorResponse1 body)
    {
        if (body.Errors is null)
        {
            return 0;
        }
        return body.Errors.Match(
            onCustomerError: e => e.Customer is null ? 0 : 1,
            onListOfString: list => list.Count,
            otherwise: _ => 1);
    }

    /// <summary>Live = anything but a terminal state. An undeclared state counts as live (never risk a duplicate).</summary>
    internal static bool IsLive(Maxio.Models.Enums.SubscriptionState? state)
    {
        if (state is null)
        {
            return true;
        }
        return !(state == Maxio.Models.Enums.SubscriptionState.Canceled
                 || state == Maxio.Models.Enums.SubscriptionState.Expired
                 || state == Maxio.Models.Enums.SubscriptionState.FailedToCreate
                 || state == Maxio.Models.Enums.SubscriptionState.Suspended
                 || state == Maxio.Models.Enums.SubscriptionState.TrialEnded);
    }

    private bool BelongsToConfiguredFamily(Maxio.Models.Subscription subscription)
    {
        var familyHandle = subscription.Product?.ProductFamily?.Handle;
        // Product details can be absent on some sites; keep what we cannot classify rather than hide it.
        return familyHandle is null || string.Equals(familyHandle, FamilyHandle, StringComparison.Ordinal);
    }

    private static SubscriptionPlanDto MapPlan(Maxio.Models.Product product) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents is long cents ? cents / 100m : null,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value,
        RequiresPaymentMethod = product.RequireCreditCard,
    };

    internal static SubscriptionDto MapSubscription(Maxio.Models.Subscription subscription)
    {
        var cents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents;
        return new SubscriptionDto
        {
            SubscriptionId = subscription.Id,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = cents,
            Price = cents is long c ? c / 100m : null,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit?.Value,
            State = subscription.State?.Value,
            // next_assessment_at: when Maxio next bills; the period end is the fallback.
            NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
        };
    }
}
