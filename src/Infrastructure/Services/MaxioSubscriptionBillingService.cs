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
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

/// <summary>
/// Maxio Advanced Billing implementation of the subscription billing capability.
///
/// Reliability model (see maxio-advanced-billing-plan.md):
/// - Duplicate prevention: every caller-triggerable write is preceded by a CLAIM row in this app's own
///   store (CatalogContext), inserted and committed before the SDK call. The store's PRIMARY KEY refuses
///   the second claim (a unique index would not be refused by the in-memory provider). On a definitive
///   provider refusal the claim is released; on an ambiguous outcome it is left in place (never silently
///   expired) and settled by re-reading Maxio with the deterministic reference.
/// - No real idempotency keys exist on either write; the injected Idempotency-Key header is not one.
///   Reconciliation uses CreateCustomer.Reference (server-enforced unique) and CreateSubscription.Reference
///   (looked up via FindSubscription, verified equal on the found record).
/// - The SDK must never resend either write: both are called with per-call MaxRetries = 0.
/// - One whole-call budget (30 s) bounds the SUM of attempts for a whole handler; options.Timeout (10 s)
///   bounds a single attempt.
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    // Plans listing: 200 is the per-page maximum on the request record; the page cap is the
    // provider-independent backstop (the SDK return type carries no page metadata), and the
    // truncation fact rides in the result (SubscriptionPlanListing.Truncated), not just the log.
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;

    // The task names eshop-pro the default subscribe target. A catalog without it fails the
    // cross-operation invariant with a clear 400 rather than a wrong subscribe.
    private const string DefaultPlanHandle = "eshop-pro";

    // Whole-call budget — the only bound that caps the sum of attempts.
    private static readonly TimeSpan TotalCallBudget = TimeSpan.FromSeconds(30);

    // A claim older than this with no recorded provider id is treated as abandoned by its holder
    // (a holder's whole-call budget is 30 s; one minute leaves ample margin) and may be settled or taken over.
    private static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromMinutes(1);

    // CreateCustomer requires first/last name; eShopOnWeb users carry only username/email.
    // Deterministic derivation — no fabricated PII.
    private const string CustomerLastName = "eShopWeb";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _dbContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext dbContext,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _dbContext = dbContext;
        _userManager = userManager;
        _settings = settings;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<SubscriptionPlanListing> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        using var budget = CreateBudget(cancellationToken);
        var (plans, truncated) = await ListPlansCoreAsync(budget.Token);
        return new SubscriptionPlanListing(plans, truncated);
    }

    /// <inheritdoc />
    public async Task<UserSubscriptionInfo> SubscribeAsync(string userId, string? planHandle, CancellationToken cancellationToken = default)
    {
        using var budget = CreateBudget(cancellationToken);

        // Cross-operation invariant: the subscribe write only accepts a plan handle the family-scoped
        // plan listing returned (the same listing GET /api/subscription-plans serves).
        var (plans, _) = await ListPlansCoreAsync(budget.Token);
        var requestedHandle = string.IsNullOrWhiteSpace(planHandle) ? DefaultPlanHandle : planHandle.Trim();
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, requestedHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            _logger.LogWarning(
                "Subscribe refused: plan '{PlanHandle}' is not offered by product family '{FamilyHandle}'.",
                requestedHandle, _settings.Value.ProductFamilyHandle);
            throw new SubscriptionPlanNotOfferedException(requestedHandle);
        }

        var customerId = await EnsureCustomerAsync(userId, budget.Token);

        // Claim → SDK call → record result. The reference is generated ONCE, deterministically, before
        // the claim insert, stored on the claim row, sent on the write, and reused verbatim by the re-read.
        var reference = $"eshop-sub-{userId}-{plan.Handle}";
        var claim = new UserMaxioSubscription(userId, plan.Handle, reference);
        _dbContext.UserMaxioSubscriptions.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync(budget.Token);
        }
        catch (Exception ex) when (IsDuplicateClaim(ex))
        {
            // The store refused this claim — the primary key on (UserId, PlanHandle) already holds one.
            Detach(claim);
            var existing = await _dbContext.UserMaxioSubscriptions
                .FirstOrDefaultAsync(s => s.UserId == userId && s.PlanHandle == plan.Handle, budget.Token);

            if (existing is null)
            {
                // Refused, then gone — a concurrent release won the race. Re-claim once for this caller.
                claim = await ReclaimSubscriptionClaimAsync(userId, plan.Handle, reference, budget.Token);
            }
            else if (existing.MaxioSubscriptionId is not null)
            {
                // Settled claim — idempotent success: return the recorded subscription with fresh state.
                var settled = await TryReturnSettledSubscriptionAsync(existing, budget.Token);
                if (settled is not null)
                {
                    return settled;
                }

                // The provider no longer holds the recorded subscription — release and take over.
                _dbContext.UserMaxioSubscriptions.Remove(existing);
                await _dbContext.SaveChangesAsync(budget.Token);
                claim = await ReclaimSubscriptionClaimAsync(userId, plan.Handle, reference, budget.Token);
            }
            else if (!IsStale(existing))
            {
                // A fresh, in-flight claim is held by another request — the double-click case. 409.
                throw new DuplicateException(
                    $"A subscription request for plan '{plan.Handle}' is already in progress for this user; try again shortly.");
            }
            else
            {
                // Stale unknown claim — settle it, or take it over when the provider definitively holds nothing.
                Subscription? found;
                try
                {
                    found = await FindSubscriptionByReferenceAsync(existing.Reference, budget.Token);
                }
                catch (MaxioProviderException reReadFailure)
                {
                    _logger.LogError(reReadFailure,
                        "Could not settle stale subscribe claim {Reference}; leaving it for the my-subscriptions sweep.",
                        existing.Reference);
                    throw new SubscriptionPendingException(
                        "The subscription request could not be confirmed and is being reconciled; please try again shortly or check GET /api/my-subscriptions.",
                        reReadFailure);
                }

                if (found?.Id is not null)
                {
                    existing.SetMaxioSubscriptionId(found.Id.Value);
                    await _dbContext.SaveChangesAsync(budget.Token);
                    _logger.LogInformation("Settled stale subscribe claim {Reference}: recorded Maxio subscription {Id}.",
                        existing.Reference, found.Id);
                    return MapSubscription(found, existing.PlanHandle);
                }

                if (found is not null)
                {
                    throw new SubscriptionPendingException(
                        "The subscription request could not be recorded (Maxio returned a subscription without an id); please try again shortly.",
                        null);
                }

                // Definitive absence (404) — release the abandoned claim and take it over.
                _dbContext.UserMaxioSubscriptions.Remove(existing);
                await _dbContext.SaveChangesAsync(budget.Token);
                claim = await ReclaimSubscriptionClaimAsync(userId, plan.Handle, reference, budget.Token);
            }
        }

        return await CreateSubscriptionWithSettlementAsync(claim, plan, customerId, reference, budget.Token);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UserSubscriptionInfo>> MySubscriptionsAsync(string userId, CancellationToken cancellationToken = default)
    {
        using var budget = CreateBudget(cancellationToken);

        var link = await _dbContext.UserMaxioCustomers.FirstOrDefaultAsync(c => c.UserId == userId, budget.Token);
        if (link is null)
        {
            // No mapped customer — no subscriptions can exist for an unmapped user (cross-operation invariant).
            return [];
        }

        int customerId;
        if (link.MaxioCustomerId is not null)
        {
            customerId = link.MaxioCustomerId.Value;
        }
        else
        {
            // Unknown customer claim — this call is one of the named settlers (§5 row 11): re-read by the
            // deterministic reference and settle. A re-read failure leaves the row unknown (logged, honest empty).
            Customer? found;
            try
            {
                found = await TryReadCustomerByReferenceAsync(link.Reference, budget.Token);
            }
            catch (MaxioProviderException ex)
            {
                _logger.LogWarning(ex, "Could not settle unknown customer claim {Reference} while listing subscriptions; returning an empty list.", link.Reference);
                return [];
            }

            if (found?.Id is not null)
            {
                link.SetMaxioCustomerId(found.Id.Value);
                await _dbContext.SaveChangesAsync(budget.Token);
                _logger.LogInformation("Settled customer claim {Reference} while listing subscriptions: recorded Maxio customer {Id}.", link.Reference, found.Id);
                customerId = found.Id.Value;
            }
            else
            {
                if (found is null && IsStale(link))
                {
                    // Definitively absent and abandoned — release so the user's next subscribe starts clean.
                    _dbContext.UserMaxioCustomers.Remove(link);
                    await _dbContext.SaveChangesAsync(budget.Token);
                    _logger.LogInformation("Released stale, absent customer claim {Reference} while listing subscriptions.", link.Reference);
                }

                return [];
            }
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, budget.Token);

        var result = new List<UserSubscriptionInfo>(subscriptions.Count);
        foreach (var item in subscriptions)
        {
            // The envelope's Subscription member is nullable — guard every item (the operation's remarks
            // note the product may also be null under the new Catalog experience).
            var subscription = item.Subscription;
            if (subscription is null)
            {
                continue;
            }

            result.Add(MapSubscription(subscription, subscription.Product?.Handle ?? string.Empty));
        }

        await SweepSubscriptionClaimsAsync(userId, result, budget.Token);

        return result;
    }

    // ------------------------------------------------------------------ ensure customer

    private async Task<int> EnsureCustomerAsync(string userId, CancellationToken ct)
    {
        var reference = $"eshop-user-{userId}";
        var claim = new UserMaxioCustomer(userId, reference);
        _dbContext.UserMaxioCustomers.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateClaim(ex))
        {
            // The store refused this claim — the primary key on UserId already holds one.
            Detach(claim);
            var existing = await _dbContext.UserMaxioCustomers.FirstOrDefaultAsync(c => c.UserId == userId, ct);

            if (existing?.MaxioCustomerId is not null)
            {
                // Settled claim — idempotent success: reuse the recorded customer.
                return existing.MaxioCustomerId.Value;
            }

            if (existing is not null && !IsStale(existing))
            {
                throw new DuplicateException("A Maxio customer is already being created for this user; try again shortly.");
            }

            if (existing is not null)
            {
                // Stale unknown claim — settle it, or take it over when the provider definitively holds nothing.
                Customer? found;
                try
                {
                    found = await TryReadCustomerByReferenceAsync(existing.Reference, ct);
                }
                catch (MaxioProviderException reReadFailure)
                {
                    _logger.LogError(reReadFailure,
                        "Could not settle stale customer claim {Reference}; leaving it for the next ensure-customer call.",
                        existing.Reference);
                    throw new MaxioProviderException(
                        "The Maxio customer request could not be confirmed and is being reconciled; please retry shortly.",
                        null, reReadFailure);
                }

                if (found?.Id is not null)
                {
                    existing.SetMaxioCustomerId(found.Id.Value);
                    await _dbContext.SaveChangesAsync(ct);
                    _logger.LogInformation("Settled stale customer claim {Reference}: recorded Maxio customer {Id}.",
                        existing.Reference, found.Id);
                    return found.Id.Value;
                }

                // Definitive absence (404) — release the abandoned claim and take it over.
                _dbContext.UserMaxioCustomers.Remove(existing);
                await _dbContext.SaveChangesAsync(ct);
            }

            claim = await ReclaimCustomerClaimAsync(userId, reference, ct);
        }

        // Pre-check (after the claim, per the plan): avoid a needless create when the customer already
        // exists at Maxio — e.g. the app store was re-seeded but the customer survived.
        var existingCustomer = await TryReadCustomerByReferenceAsync(reference, ct);
        if (existingCustomer?.Id is not null)
        {
            claim.SetMaxioCustomerId(existingCustomer.Id.Value);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Ensure-customer pre-check found Maxio customer {Id} for reference {Reference}.",
                existingCustomer.Id, reference);
            return existingCustomer.Id.Value;
        }

        var applicationUser = await _userManager.FindByIdAsync(userId);
        if (applicationUser is null)
        {
            await ReleaseClaimAsync(claim, ct);
            throw new UserNotFoundException(userId);
        }

        var email = applicationUser.Email ?? applicationUser.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            await ReleaseClaimAsync(claim, ct);
            throw new MaxioProviderException("Cannot derive a customer email for this user; the subscription was not created.", null, null);
        }

        // Deterministic name derivation — eShopOnWeb users carry no name fields (plan assumption D).
        var atIndex = email.IndexOf('@');
        var firstName = atIndex > 0 ? email[..atIndex] : email;

        try
        {
            var response = await CallSdkAsync(
                () => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = firstName,
                                LastName = CustomerLastName,
                                Email = email,
                                Reference = reference
                            }
                        }
                    },
                    new RequestOptions { MaxRetries = 0 },
                    cancellationToken: ct),
                "creating the Maxio customer");

            var newCustomerId = response.Customer.Id;
            if (newCustomerId is null)
            {
                // 2xx without a usable customer id — outcome unknown; settle by re-reading.
                _logger.LogWarning("CreateCustomer returned 2xx without a customer id (reference {Reference}); settling by re-read.", reference);
                return await SettleUnknownCustomerAsync(claim, reference, null, ct);
            }

            claim.SetMaxioCustomerId(newCustomerId.Value);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Ensured Maxio customer {CustomerId} for reference {Reference}.", newCustomerId, reference);
            return newCustomerId.Value;
        }
        catch (ApiException<CreateCustomerError> ex) when ((int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500)
        {
            // Definitive provider rejection — the write did not land. The reference is server-enforced
            // unique, so a duplicate-reference rejection means the customer exists: settle by re-reading
            // before releasing.
            Customer? found = null;
            try
            {
                found = await TryReadCustomerByReferenceAsync(reference, ct);
            }
            catch (MaxioProviderException)
            {
                // Settlement read failed — fall through to release + surface the rejection.
            }

            if (found?.Id is not null)
            {
                claim.SetMaxioCustomerId(found.Id.Value);
                await _dbContext.SaveChangesAsync(ct);
                _logger.LogInformation("Settled definitive customer rejection by re-read: recorded Maxio customer {Id}.", found.Id);
                return found.Id.Value;
            }

            await ReleaseClaimAsync(claim, ct);
            throw DescribeCreateCustomerError(ex);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            // 5xx — the provider may have acted. Settle by re-reading with the reference we sent.
            return await SettleUnknownCustomerAsync(claim, reference, ex, ct);
        }
        catch (MaxioProviderException ex) when (ex.ProviderStatusCode is >= 400 and < 500)
        {
            // Definitive rejection translated at the boundary (e.g. an unreadable 4xx error body — the
            // request was rejected; only the detail was lost).
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
        catch (MaxioProviderException ex)
        {
            // No usable response (transport/timeout/credential) or an unreadable 2xx — outcome unknown.
            return await SettleUnknownCustomerAsync(claim, reference, ex, ct);
        }
    }

    private async Task<int> SettleUnknownCustomerAsync(UserMaxioCustomer claim, string reference, Exception? originalFailure, CancellationToken ct)
    {
        _logger.LogWarning("Ensure-customer outcome unknown for reference {Reference}; settling by re-reading Maxio.", reference);

        Customer? found;
        try
        {
            found = await TryReadCustomerByReferenceAsync(reference, ct);
        }
        catch (MaxioProviderException reReadFailure)
        {
            // The re-read failed too — the outcome stays unknown. The claim row is left in place (never
            // silently expired); the next ensure-customer / my-subscriptions call settles it.
            _logger.LogError(reReadFailure,
                "Could not settle unknown customer outcome for {Reference}; leaving the claim for the next ensure-customer call.",
                reference);
            throw new MaxioProviderException(
                "The Maxio customer request could not be confirmed and is being reconciled; please retry shortly.",
                ProviderStatusOf(originalFailure), originalFailure ?? reReadFailure);
        }

        if (found?.Id is not null)
        {
            claim.SetMaxioCustomerId(found.Id.Value);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Settled unknown customer outcome: recorded Maxio customer {Id} for reference {Reference}.", found.Id, reference);
            return found.Id.Value;
        }

        // Definitively absent (404) — the provider holds nothing under this reference. Release the claim;
        // the user may retry.
        await ReleaseClaimAsync(claim, ct);
        throw new MaxioProviderException(
            $"Maxio could not be reached reliably and no customer with reference '{reference}' exists; the request did not go through — you may retry.",
            ProviderStatusOf(originalFailure), originalFailure);
    }

    // ------------------------------------------------------------------ subscribe (holder path)

    private async Task<UserSubscriptionInfo> CreateSubscriptionWithSettlementAsync(
        UserMaxioSubscription claim, SubscriptionPlanInfo plan, int customerId, string reference, CancellationToken ct)
    {
        try
        {
            var response = await CallSdkAsync(
                () => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                Reference = reference
                            }
                        }
                    },
                    // The SDK must never resend this write (408/425/429/503 are retried on every method).
                    new RequestOptions { MaxRetries = 0 },
                    cancellationToken: ct),
                "creating the subscription");

            var created = response.Subscription;
            if (created?.Id is null)
            {
                // 2xx but no usable subscription — outcome unknown; settle by re-reading.
                _logger.LogWarning("CreateSubscription returned 2xx without a usable subscription (reference {Reference}); settling by re-read.", reference);
                return await SettleUnknownSubscriptionAsync(claim, reference, null, ct);
            }

            claim.SetMaxioSubscriptionId(created.Id.Value);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation(
                "Subscribed reference {Reference}: Maxio subscription {Id}, state {State}, next billing {NextBillingAt}.",
                reference, created.Id, created.State?.Value, created.CurrentPeriodEndsAt);
            return MapSubscription(created, claim.PlanHandle);
        }
        catch (ApiException<CreateSubscriptionError> ex) when ((int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500)
        {
            // Definitive provider rejection — the write did not land. Release the claim, surface the detail.
            await ReleaseClaimAsync(claim, ct);
            throw DescribeCreateSubscriptionError(ex);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            // 5xx — the provider may have acted. Settle by re-reading with the reference we sent.
            return await SettleUnknownSubscriptionAsync(claim, reference, ex, ct);
        }
        catch (MaxioProviderException ex) when (ex.ProviderStatusCode is >= 400 and < 500)
        {
            // Definitive rejection translated at the boundary (e.g. an unreadable 4xx error body).
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
        catch (MaxioProviderException ex)
        {
            // No usable response (transport/timeout/credential) or an unreadable 2xx — outcome unknown.
            return await SettleUnknownSubscriptionAsync(claim, reference, ex, ct);
        }
    }

    private async Task<UserSubscriptionInfo> SettleUnknownSubscriptionAsync(
        UserMaxioSubscription claim, string reference, Exception? originalFailure, CancellationToken ct)
    {
        _logger.LogWarning("Subscribe outcome unknown for reference {Reference}; settling by re-reading Maxio.", reference);

        Subscription? found;
        try
        {
            found = await FindSubscriptionByReferenceAsync(reference, ct);
        }
        catch (MaxioProviderException reReadFailure)
        {
            // The re-read failed too — the outcome stays unknown. The claim row is left in place (never
            // silently expired); GET /api/my-subscriptions sweeps and settles it.
            _logger.LogError(reReadFailure,
                "Could not settle unknown subscribe outcome for {Reference}; leaving the claim for the my-subscriptions sweep.",
                reference);
            throw new SubscriptionPendingException(
                "The subscription request could not be confirmed and is being reconciled; please try again shortly or check GET /api/my-subscriptions.",
                reReadFailure);
        }

        if (found?.Id is not null)
        {
            claim.SetMaxioSubscriptionId(found.Id.Value);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Settled unknown subscribe outcome: recorded Maxio subscription {Id} for reference {Reference}.", found.Id, reference);
            return MapSubscription(found, claim.PlanHandle);
        }

        if (found is not null)
        {
            throw new SubscriptionPendingException(
                "The subscription request could not be recorded (Maxio returned a subscription without an id); please try again shortly.",
                null);
        }

        // Definitively absent (404) — the provider holds nothing under this reference. Release the claim;
        // the user may retry.
        await ReleaseClaimAsync(claim, ct);
        throw new MaxioProviderException(
            $"Maxio could not be reached reliably and no subscription with reference '{reference}' exists; the request did not go through — you may retry.",
            ProviderStatusOf(originalFailure), originalFailure);
    }

    private async Task<UserSubscriptionInfo?> TryReturnSettledSubscriptionAsync(UserMaxioSubscription claim, CancellationToken ct)
    {
        try
        {
            var current = await FindSubscriptionByReferenceAsync(claim.Reference, ct);
            if (current is not null)
            {
                return MapSubscription(current, claim.PlanHandle);
            }

            // 404 — the recorded subscription is gone from the provider; the caller releases and takes over.
            return null;
        }
        catch (MaxioProviderException ex)
        {
            // Provider unreachable — report the recorded subscription without fresh state rather than failing.
            _logger.LogWarning(ex,
                "Could not re-read recorded subscription {Reference}; returning the recorded id without fresh state.",
                claim.Reference);
            return new UserSubscriptionInfo(
                claim.MaxioSubscriptionId, claim.Reference, claim.PlanHandle,
                null, null, null, null, null, null);
        }
    }

    // ------------------------------------------------------------------ plans listing

    private async Task<(IReadOnlyList<SubscriptionPlanInfo> Plans, bool Truncated)> ListPlansCoreAsync(CancellationToken ct)
    {
        var familyHandle = _settings.Value.ProductFamilyHandle
            ?? throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");

        var plans = new List<SubscriptionPlanInfo>();
        var truncated = false;

        // The SDK has no paging helper for this operation; the app drives Page itself and stops on a
        // short page, under a page cap that does not depend on the provider's cooperation.
        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await CallSdkAsync(
                    () => _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            // The request record documents "the product family's id or its handle prefixed with handle:".
                            ProductFamilyId = $"handle:{familyHandle}",
                            Page = page,
                            PerPage = PlansPerPage
                        },
                        cancellationToken: ct),
                    "listing the product family's products");
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match<MaxioProviderException>(
                    onString: message => new MaxioProviderException(
                        $"Maxio rejected the subscription-plan listing (HTTP {(int)ex.StatusCode}): {message}",
                        (int)ex.StatusCode, ex),
                    otherwise: raw => new MaxioProviderException(
                        $"Maxio returned HTTP {(int)raw.StatusCode} listing the subscription plans: {raw.ReadAsString()}",
                        (int)ex.StatusCode, ex));
            }

            foreach (var item in items)
            {
                var product = item.Product; // required envelope member — non-null
                // Defensive filters: archived and handle-less items are not subscribable plans.
                if (product.Handle is null || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlanInfo(
                    product.Handle,
                    product.Name,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard,
                    product.Taxable));
            }

            if (items.Count < PlansPerPage)
            {
                break; // short page — the listing is complete
            }

            if (page >= MaxPlanPages)
            {
                truncated = true;
                _logger.LogWarning(
                    "Subscription-plan listing hit the page cap ({MaxPlanPages} pages x {PerPage}); the result is truncated.",
                    MaxPlanPages, PlansPerPage);
                break;
            }
        }

        return (plans, truncated);
    }

    // ------------------------------------------------------------------ my subscriptions support

    private async Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        try
        {
            return await CallSdkAsync(
                () => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                    cancellationToken: ct),
                "listing the customer's subscriptions");
        }
        catch (ApiException<RawError> ex)
        {
            throw new MaxioProviderException(
                $"Maxio returned HTTP {(int)ex.StatusCode} listing the customer's subscriptions: {ex.Error.ReadAsString()}",
                (int)ex.StatusCode, ex);
        }
    }

    private async Task SweepSubscriptionClaimsAsync(string userId, IReadOnlyList<UserSubscriptionInfo> listed, CancellationToken ct)
    {
        var pendingClaims = await _dbContext.UserMaxioSubscriptions
            .Where(s => s.UserId == userId && s.MaxioSubscriptionId == null)
            .ToListAsync(ct);

        foreach (var claim in pendingClaims)
        {
            var match = listed.FirstOrDefault(s => string.Equals(s.Reference, claim.Reference, StringComparison.Ordinal));
            if (match is not null && match.MaxioSubscriptionId is not null)
            {
                claim.SetMaxioSubscriptionId(match.MaxioSubscriptionId.Value);
                await _dbContext.SaveChangesAsync(ct);
                _logger.LogInformation("Sweep settled subscribe claim {Reference}: recorded Maxio subscription {Id}.",
                    claim.Reference, match.MaxioSubscriptionId);
            }
            else if (IsStale(claim))
            {
                // The provider holds nothing under this reference and the claim is abandoned — release it.
                _dbContext.UserMaxioSubscriptions.Remove(claim);
                await _dbContext.SaveChangesAsync(ct);
                _logger.LogInformation("Sweep released stale, unmatched subscribe claim {Reference}.", claim.Reference);
            }

            // Fresh + unmatched: another request may still be in flight — leave the claim in place.
        }
    }

    // ------------------------------------------------------------------ SDK call wrappers

    private async Task<Customer?> TryReadCustomerByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await CallSdkAsync(
                () => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: ct),
                "reading the customer by reference");
            return response.Customer; // required envelope member — non-null
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Absence, not error (defensive directive H: 404 means "no customer"; any other non-success is an error).
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw new MaxioProviderException(
                $"Maxio returned HTTP {(int)ex.StatusCode} reading the customer by reference: {ex.Error.ReadAsString()}",
                (int)ex.StatusCode, ex);
        }
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await CallSdkAsync(
                () => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: ct),
                "finding the subscription by reference");

            var found = response.Subscription; // nullable envelope — guard
            if (found is null)
            {
                // 2xx without a subscription object — an unreadable answer, not a confirmed absence.
                throw new MaxioProviderException("Maxio returned a subscription lookup without a subscription.", null, null);
            }

            if (!string.Equals(found.Reference, reference, StringComparison.Ordinal))
            {
                // Belt-and-braces (cross-operation invariant): the re-read matches exactly what the write carried.
                _logger.LogWarning("FindSubscription({Reference}) returned a subscription with a different reference; treating as absent.", reference);
                return null;
            }

            return found;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            // 404 — definitive absence.
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            throw new MaxioProviderException(
                $"Maxio returned HTTP {(int)ex.StatusCode} looking up the subscription by reference: {(ex.Error.TryGetRawError(out var raw) ? raw.ReadAsString() : string.Empty)}",
                (int)ex.StatusCode, ex);
        }
    }

    /// <summary>
    /// The one home for the common SDK failure leaves: a body that does not match its declared type,
    /// a timed-out attempt, an unusable response, or a credential problem — converted to the app's
    /// single provider-failure type. Typed per-operation errors (ApiException&lt;TError&gt;) are NOT
    /// caught here; each call site handles its own error case.
    /// </summary>
    private static async Task<T> CallSdkAsync<T>(Func<Task<T>> call, string operation)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            // Keep the status: an unreadable 4xx error body means the request was rejected (only the
            // detail is lost); an unreadable 2xx means the outcome is unknown.
            throw new MaxioProviderException(
                $"Maxio returned a response that could not be processed ({operation}).",
                (int?)ex.StatusCode, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new MaxioProviderException($"Maxio did not answer within {ex.Timeout} ({operation}).", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new MaxioProviderException($"Maxio was unreachable ({operation}).", null, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new MaxioProviderException($"Maxio credentials are missing or could not be applied ({operation}).", null, ex);
        }
    }

    private static MaxioProviderException DescribeCreateSubscriptionError(ApiException<CreateSubscriptionError> ex)
    {
        return ex.Error.Match<MaxioProviderException>(
            onErrorListResponseModel: errorList => new MaxioProviderException(
                $"Maxio rejected the subscription: {string.Join("; ", errorList.Errors)}",
                (int)ex.StatusCode, ex),
            otherwise: raw => new MaxioProviderException(
                $"Maxio returned HTTP {(int)raw.StatusCode} creating the subscription: {raw.ReadAsString()}",
                (int)ex.StatusCode, ex));
    }

    private static MaxioProviderException DescribeCreateCustomerError(ApiException<CreateCustomerError> ex)
    {
        return ex.Error.Match<MaxioProviderException>(
            onCustomerErrorResponseModel: model => new MaxioProviderException(
                $"Maxio rejected the customer: {DescribeCustomerErrors(model.Errors)}",
                (int)ex.StatusCode, ex),
            otherwise: raw => new MaxioProviderException(
                $"Maxio returned HTTP {(int)raw.StatusCode} creating the customer: {raw.ReadAsString()}",
                (int)ex.StatusCode, ex));
    }

    private static string DescribeCustomerErrors(ErrorsCustomerErrorResponse? errors)
    {
        if (errors is null)
        {
            return "validation failed";
        }

        if (errors.TryGetCustomerError(out var customerError))
        {
            return customerError.Customer ?? "validation failed";
        }

        if (errors.TryGetListOfString(out var listOfStrings))
        {
            return string.Join("; ", listOfStrings);
        }

        // End the chain on the Unknown slot so an unrecognised body is handled on purpose.
        if (errors.TryGetUnknown(out var unknown))
        {
            return unknown.GetRawText();
        }

        return "validation failed";
    }

    // ------------------------------------------------------------------ claim helpers

    private async Task<UserMaxioCustomer> ReclaimCustomerClaimAsync(string userId, string reference, CancellationToken ct)
    {
        var reclaim = new UserMaxioCustomer(userId, reference);
        _dbContext.UserMaxioCustomers.Add(reclaim);
        try
        {
            await _dbContext.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateClaim(ex))
        {
            Detach(reclaim);
            throw new DuplicateException("A Maxio customer is already being created for this user; try again shortly.");
        }

        return reclaim;
    }

    private async Task<UserMaxioSubscription> ReclaimSubscriptionClaimAsync(string userId, string planHandle, string reference, CancellationToken ct)
    {
        var reclaim = new UserMaxioSubscription(userId, planHandle, reference);
        _dbContext.UserMaxioSubscriptions.Add(reclaim);
        try
        {
            await _dbContext.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateClaim(ex))
        {
            Detach(reclaim);
            throw new DuplicateException($"A subscription request for plan '{planHandle}' is already being processed for this user.");
        }

        return reclaim;
    }

    private async Task ReleaseClaimAsync<T>(T claim, CancellationToken ct) where T : class
    {
        try
        {
            _dbContext.Set<T>().Remove(claim);
            await _dbContext.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            // A failed release leaves the claim row in place — the reconciliation sweep settles it later.
            // Never mask the provider error this release was handling.
            _logger.LogError(ex, "Could not release the claim row; it will be settled by the reconciliation sweep.");
        }
    }

    private void Detach<T>(T entity) where T : class
    {
        _dbContext.Entry(entity).State = EntityState.Detached;
    }

    /// <summary>
    /// The store's refusal of a duplicate claim. Every real provider surfaces a PK/unique violation as
    /// DbUpdateException; the EF Core in-memory provider refuses a duplicate primary key with a bare
    /// ArgumentException ("An item with the same key has already been added") — verified against
    /// Microsoft.EntityFrameworkCore.InMemory 8.0.2. Unique indexes are deliberately NOT relied on:
    /// the in-memory provider does not enforce them.
    /// </summary>
    private static bool IsDuplicateClaim(Exception ex) =>
        ex is DbUpdateException ||
        (ex is ArgumentException argumentEx &&
         argumentEx.Message.Contains("same key", StringComparison.OrdinalIgnoreCase));

    private static bool IsStale(UserMaxioCustomer claim) => DateTimeOffset.UtcNow - claim.CreatedAt > ClaimStaleAfter;

    private static bool IsStale(UserMaxioSubscription claim) => DateTimeOffset.UtcNow - claim.CreatedAt > ClaimStaleAfter;

    private static int? ProviderStatusOf(Exception? exception) => exception switch
    {
        ApiException api => (int?)api.StatusCode,
        MaxioProviderException provider => provider.ProviderStatusCode,
        _ => null
    };

    /// <summary>
    /// One home for the whole-call budget: the only bound that caps the SUM of attempts (options.Timeout
    /// bounds a single attempt). Links the caller's token — the endpoints pass HttpContext.RequestAborted —
    /// so a disconnected client stops the outbound work.
    /// </summary>
    private CancellationTokenSource CreateBudget(CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TotalCallBudget);
        return cts;
    }

    private static UserSubscriptionInfo MapSubscription(Subscription subscription, string planHandle) =>
        new(
            subscription.Id,
            subscription.Reference,
            planHandle,
            subscription.Product?.Name,
            subscription.Product?.PriceInCents ?? subscription.ProductPriceInCents,
            subscription.State?.Value,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.CreatedAt);
}