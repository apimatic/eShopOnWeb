using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

/// <summary>
/// Recurring-subscription billing against Maxio Advanced Billing, implemented per
/// maxio-advanced-billing-plan.md (contract sheet §2). Maxio is the system of record; the
/// app-owned EF claim store (primary key = deterministic reference) prevents duplicate
/// customers/subscriptions before any write reaches the provider, and unknown outcomes are
/// settled by reconciliation re-reads — never reported as failures blindly.
/// </summary>
/// <remarks>
/// Both writes (CreateCustomer, CreateSubscription) carry <see cref="RequestOptions.MaxRetries"/>=0:
/// the SDK never resends them, and ambiguity is settled by reconciliation, never by retry
/// (plan §5 rows 4–5). All calls pass the caller's cancellation token; the per-attempt
/// timeout (30 s, set at registration) bounds each attempt.
/// </remarks>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    /// <summary>Per-page size for the plan walk — the provider maximum per the request-record docs.</summary>
    private const int PlanPageSize = 200;

    /// <summary>Page-cap backstop so the plan walk is never unbounded (plan §5 row 10).</summary>
    private const int MaxPlanPages = 50;

    /// <summary>
    /// Writes are never resent by the SDK: MaxRetries = 0 per call. The injected
    /// Idempotency-Key header (fresh Guid per call) is not a key and is not cited as one.
    /// </summary>
    private static readonly RequestOptions NoRetryWrites = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubscriptionPlanInfo>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var productFamilyId = $"handle:{_options.Value.ProductFamilyHandle}";
        var plans = new List<SubscriptionPlanInfo>();

        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages)
            {
                // The page cap is a backstop, not a silent truncation: hitting it means the
                // result would be partial, and a partial plan list is a wrong answer (plan §5 row 10).
                _logger.LogError("The plan listing for family {ProductFamilyId} exceeded {MaxPlanPages} pages.", productFamilyId, MaxPlanPages);
                throw new MaxioSubscriptionException(
                    $"The plan catalog for family '{_options.Value.ProductFamilyHandle}' exceeded the maximum of {MaxPlanPages} pages and could not be listed in full.");
            }

            IReadOnlyList<ProductResponse> batch;
            try
            {
                batch = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        // Request-record doc: "Either the product family's id or its handle prefixed with handle:"
                        ProductFamilyId = productFamilyId,
                        Page = page,
                        PerPage = PlanPageSize,
                        IncludeArchived = false
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: message => new MaxioSubscriptionException(
                        $"Maxio refused the plan listing: {Truncate(message)}", (int)ex.StatusCode, ex),
                    otherwise: raw => new MaxioSubscriptionException(
                        $"Maxio returned HTTP {(int)raw.StatusCode} for the plan listing.", (int)raw.StatusCode, ex));
            }
            catch (SdkException ex)
            {
                throw TranslateReadFailure("plan listing", ex);
            }

            foreach (var item in batch)
            {
                var product = item.Product;   // required envelope member
                if (product.ArchivedAt is not null)
                {
                    continue;   // drop archived products (plan step 2)
                }

                plans.Add(new SubscriptionPlanInfo(
                    Handle: product.Handle,
                    Name: product.Name,
                    Description: product.Description,
                    PriceInCents: product.PriceInCents,
                    Interval: product.Interval,
                    IntervalUnit: product.IntervalUnit?.Value,
                    TrialPriceInCents: product.TrialPriceInCents,
                    RequireCreditCard: product.RequireCreditCard,
                    Taxable: product.Taxable));
            }

            // The walk ends on an empty/short result set (request-record docs); the page cap above
            // is the bound that does not depend on the provider's cooperation.
            if (batch.Count < PlanPageSize)
            {
                break;
            }
        }

        return plans;
    }

    /// <inheritdoc />
    public async Task<UserSubscriptionInfo> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required.", nameof(userName));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        // Cross-operation invariant 1: the requested plan must be one of the configured
        // family's products — validated against a fresh family listing, before any write.
        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(
                $"Plan '{planHandle}' is not available in the configured product family.");
        }

        // Cross-operation invariant 2: the customer id comes from the app's ensure-customer
        // store (the earlier call whose result the app stored), never from the caller.
        var customerId = await EnsureCustomerAsync(userName, cancellationToken);

        var reference = BuildSubscriptionReference(userName, planHandle);

        // Claim BEFORE the SDK call: the store's primary key (the deterministic reference)
        // refuses a second claim for the same (user, plan), even under concurrency and on
        // the in-memory provider (plan §5 row 9, DUPLICATE CLAIMS).
        var claim = new MaxioSubscriptionClaim
        {
            Reference = reference,
            UserName = userName,
            ProductHandle = planHandle,
            CustomerId = customerId,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        _db.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // PK refusal — a duplicate claim for the same (user, plan). Relational providers
            // wrap the violation in DbUpdateException; the in-memory provider raises a raw
            // ArgumentException from its key dictionary. The conflict handler re-queries the
            // store, so a false positive cannot masquerade as a resolved conflict.
            return await ResolveSubscriptionConflictAsync(claim, ex, cancellationToken);
        }

        // First-billing date: the CreateSubscription member doc is explicit — "If you provide a
        // next_billing_at timestamp that is in the future, no trial or initial charges will be
        // applied when you create the subscription. In fact, no payment will be captured at all."
        // Without it, any initial charge is assessed at creation and "if the card cannot be
        // successfully charged, the subscription will not be created" — the seeded demo plans
        // carry an initial balance and require no payment method (task fact, confirmed by live
        // traffic), so the first billing is scheduled one interval out instead of capturing at
        // signup. The interval comes from the validated plan listing; a plan without a declared
        // interval defaults to one month.
        var nextBillingAt = string.Equals(plan.IntervalUnit, "day", StringComparison.OrdinalIgnoreCase)
            ? DateTimeOffset.UtcNow.AddDays(plan.Interval ?? 1)
            : DateTimeOffset.UtcNow.AddMonths(plan.Interval ?? 1);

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
                            CustomerId = customerId,
                            ProductHandle = planHandle,
                            Reference = reference,
                            NextBillingAt = nextBillingAt
                        }
                    }
                },
                NoRetryWrites,
                cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            // The provider answered with an error: the write was refused. Release the claim
            // so a corrected retry can proceed (plan, DUPLICATE CLAIMS).
            var detail = ex.Error.Match(
                onErrorListResponseModel: errors => string.Join("; ", errors.Errors),
                otherwise: raw => $"HTTP {(int)raw.StatusCode}: {Truncate(raw.ReadAsString())}");
            _logger.LogWarning(ex, "Maxio refused the subscription create for reference {Reference}: {Detail}", reference, detail);
            await ReleaseClaimAsync(claim, cancellationToken);
            throw new MaxioSubscriptionException($"Maxio refused the subscription: {detail}", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 400)
        {
            // Provider refused; only the error detail was lost. Keep the status.
            await ReleaseClaimAsync(claim, cancellationToken);
            throw new MaxioSubscriptionException(
                "Maxio refused the subscription, but the error detail could not be read.", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // A 2xx body that does not match: the create may have landed — settle, don't report failure.
            return await SettleUnknownSubscriptionAsync(claim, ex, "the success body could not be read", cancellationToken);
        }
        catch (SdkTimeoutException ex)
        {
            return await SettleUnknownSubscriptionAsync(claim, ex, "the attempt timed out", cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleUnknownSubscriptionAsync(claim, ex, "the connection failed", cancellationToken);
        }
        catch (AuthSchemeException ex)
        {
            // Credential fault — nothing was sent; safe to release the claim.
            await ReleaseClaimAsync(claim, cancellationToken);
            throw new MaxioSubscriptionException("Maxio credentials are missing or were rejected.", null, ex);
        }

        if (response.Subscription is null)
        {
            // An unreadable/empty write response is an unknown outcome, not a domain absence.
            return await SettleUnknownSubscriptionAsync(claim, null, "the create returned an empty body", cancellationToken);
        }

        await SettleSubscriptionClaimAsync(claim, response, cancellationToken);
        return MapSubscription(response);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UserSubscriptionInfo>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required.", nameof(userName));
        }

        var reference = BuildCustomerReference(userName);

        CustomerResponse customer;
        try
        {
            customer = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException ex) when ((int)ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            // Authoritative absence (Case B 404): the user has no Maxio customer yet — hence no subscriptions.
            return Array.Empty<UserSubscriptionInfo>();
        }
        catch (ApiException<RawError> ex)
        {
            throw new MaxioSubscriptionException(
                $"Maxio returned HTTP {(int)ex.StatusCode} while resolving the customer for this user.", (int)ex.StatusCode, ex);
        }
        catch (SdkException ex)
        {
            throw TranslateReadFailure("customer lookup", ex);
        }

        if (customer.Customer.Id is not int customerId)
        {
            throw new MaxioSubscriptionException(
                "Maxio returned a customer without an id for this user's reference.", 502);
        }

        try
        {
            var subscriptions = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            return subscriptions
                .Where(r => r.Subscription is not null)
                .Select(MapSubscription)
                .ToList();
        }
        catch (ApiException<RawError> ex)
        {
            throw new MaxioSubscriptionException(
                $"Maxio returned HTTP {(int)ex.StatusCode} while listing the customer's subscriptions.", (int)ex.StatusCode, ex);
        }
        catch (SdkException ex)
        {
            throw TranslateReadFailure("subscription listing", ex);
        }
    }

    // ---------------------------------------------------------------------
    // Ensure-customer (idempotent per user): claim → lookup → create → record.
    // ---------------------------------------------------------------------

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(userName);

        var claim = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(c => c.Reference == reference, cancellationToken);

        if (claim is not null)
        {
            if (claim.CustomerId is int settledId)
            {
                return settledId;
            }

            // Claim exists but is unsettled (an earlier run died mid-flight): reconcile via the provider.
            var (recovered, lookupFailed) = await ReadCustomerOrNullAsync(reference, cancellationToken);
            if (recovered?.Customer.Id is int recoveredId)
            {
                await SettleCustomerClaimAsync(claim, recoveredId, cancellationToken);
                return recoveredId;
            }

            if (lookupFailed)
            {
                throw new MaxioSubscriptionException(
                    "Maxio was unreachable while resolving the customer for this user; no customer was created. Try again shortly.", 503);
            }

            // Genuinely absent: fall through and create under the existing claim.
        }
        else
        {
            var (firstName, lastName) = DeriveName(userName);
            claim = new MaxioCustomerClaim
            {
                Reference = reference,
                UserName = userName,
                Email = userName,
                FirstName = firstName,
                LastName = lastName,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _db.MaxioCustomerClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                // PK refusal: a concurrent caller claimed this user first — the claim precedes
                // the SDK call. Relational providers wrap the violation in DbUpdateException;
                // the in-memory provider raises a raw ArgumentException (verified in tests).
                _db.ChangeTracker.Clear();
                var existing = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(c => c.Reference == reference, cancellationToken);
                if (existing is null)
                {
                    throw new MaxioSubscriptionException("The customer claim conflict could not be resolved.", 409, ex);
                }

                if (existing.CustomerId is int existingId)
                {
                    return existingId;
                }

                var (found, foundFailed) = await ReadCustomerOrNullAsync(reference, cancellationToken);
                if (found?.Customer.Id is int foundId)
                {
                    await SettleCustomerClaimAsync(existing, foundId, cancellationToken);
                    return foundId;
                }

                if (foundFailed)
                {
                    throw new MaxioSubscriptionException(
                        "Maxio was unreachable while resolving the customer for this user; no customer was created. Try again shortly.", 503, ex);
                }

                throw new MaxioSubscriptionException(
                    "A Maxio customer is already being created for this user; try again shortly.", 409, ex);
            }
        }

        // The claim is ours (or reused); resolve the provider-side customer by the same reference.
        var (existingCustomer, existingLookupFailed) = await ReadCustomerOrNullAsync(reference, cancellationToken);
        if (existingCustomer?.Customer.Id is int existingCustomerId)
        {
            await SettleCustomerClaimAsync(claim, existingCustomerId, cancellationToken);
            return existingCustomerId;
        }

        if (existingLookupFailed)
        {
            throw new MaxioSubscriptionException(
                "Maxio was unreachable while looking up the customer by reference; no customer was created.", 502);
        }

        // Authoritative 404: create the customer. The provider enforces reference uniqueness
        // ("you can only create one customer for a given reference value") — the cross-process
        // backstop behind the app-owned claim (plan §5 row 5).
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
                            FirstName = claim.FirstName,
                            LastName = claim.LastName,
                            Email = claim.Email,
                            Reference = reference
                        }
                    }
                },
                NoRetryWrites,
                cancellationToken);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = DescribeCustomerError(ex.Error);
            _logger.LogWarning(ex, "Maxio refused the customer create for reference {Reference}: {Detail}", reference, detail);

            if ((int)ex.StatusCode == (int)HttpStatusCode.UnprocessableEntity)
            {
                // Duplicate-reference refusal (a race with another process): the customer
                // exists — recover it by the same reference instead of failing.
                var (recovered, recoveredFailed) = await ReadCustomerOrNullAsync(reference, cancellationToken);
                if (recovered?.Customer.Id is int recoveredRaceId)
                {
                    await SettleCustomerClaimAsync(claim, recoveredRaceId, cancellationToken);
                    return recoveredRaceId;
                }

                if (recoveredFailed)
                {
                    _logger.LogError(
                        "Customer create for reference {Reference} was refused as a duplicate and the recovery lookup failed; the claim is retained.",
                        reference);
                    throw new MaxioSubscriptionException(
                        "Maxio reports the customer already exists, but it could not be recovered; try again shortly.", 503, ex);
                }
            }

            await ReleaseClaimAsync(claim, cancellationToken);
            throw new MaxioSubscriptionException($"Maxio refused the customer: {detail}", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 400)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw new MaxioSubscriptionException(
                "Maxio refused the customer create, but the error detail could not be read.", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            return await SettleUnknownCustomerAsync(claim, ex, "the success body could not be read", cancellationToken);
        }
        catch (SdkTimeoutException ex)
        {
            return await SettleUnknownCustomerAsync(claim, ex, "the attempt timed out", cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleUnknownCustomerAsync(claim, ex, "the connection failed", cancellationToken);
        }
        catch (AuthSchemeException ex)
        {
            // Credential fault — nothing was sent; safe to release the claim.
            await ReleaseClaimAsync(claim, cancellationToken);
            throw new MaxioSubscriptionException("Maxio credentials are missing or were rejected.", null, ex);
        }

        if (created.Customer.Id is int createdId)
        {
            await SettleCustomerClaimAsync(claim, createdId, cancellationToken);
            return createdId;
        }

        return await SettleUnknownCustomerAsync(claim, null, "the create returned a customer without an id", cancellationToken);
    }

    // ---------------------------------------------------------------------
    // Reconciliation (UNKNOWN OUTCOMES): settle inside the failing write's own catch.
    // ---------------------------------------------------------------------

    private async Task<UserSubscriptionInfo> SettleUnknownSubscriptionAsync(
        MaxioSubscriptionClaim claim, Exception? cause, string reason, CancellationToken cancellationToken)
    {
        _logger.LogWarning(cause, "Subscription create outcome unknown ({Reason}) for reference {Reference}; reconciling.", reason, claim.Reference);

        var (found, lookupFailed) = await FindSubscriptionByReferenceAsync(claim.Reference, cancellationToken);
        if (found?.Subscription is not null)
        {
            await SettleSubscriptionClaimAsync(claim, found, cancellationToken);
            _logger.LogInformation(
                "Subscription create settled by reconciliation: reference {Reference}, id {Id}.",
                claim.Reference, found.Subscription.Id);
            return MapSubscription(found);
        }

        if (lookupFailed)
        {
            // Outcome remains unknown: retain the claim (a later attempt settles it through the
            // conflict path) and report 503 — never a blind failure report.
            _logger.LogError(
                "Subscription create outcome remains UNKNOWN for reference {Reference}: the reconciliation lookup failed. Claim retained.",
                claim.Reference);
            throw new MaxioSubscriptionException(
                "The subscription request reached Maxio but its outcome is unknown; try again shortly — a later request will reconcile it.", 503, cause);
        }

        // Authoritative 404 on the re-read: the write did not land. Release the claim, report failure.
        await ReleaseClaimAsync(claim, cancellationToken);
        _logger.LogWarning("Subscription create did not land: reference {Reference} ({Reason}).", claim.Reference, reason);
        throw new MaxioSubscriptionException(
            "The subscription could not be created; Maxio does not show it under this reference.", null, cause);
    }

    private async Task<int> SettleUnknownCustomerAsync(
        MaxioCustomerClaim claim, Exception? cause, string reason, CancellationToken cancellationToken)
    {
        _logger.LogWarning(cause, "Customer create outcome unknown ({Reason}) for reference {Reference}; reconciling.", reason, claim.Reference);

        var (customer, lookupFailed) = await ReadCustomerOrNullAsync(claim.Reference, cancellationToken);
        if (customer?.Customer.Id is int settledId)
        {
            await SettleCustomerClaimAsync(claim, settledId, cancellationToken);
            _logger.LogInformation("Customer create settled by reconciliation: reference {Reference}, id {Id}.", claim.Reference, settledId);
            return settledId;
        }

        if (lookupFailed)
        {
            _logger.LogError(
                "Customer create outcome remains UNKNOWN for reference {Reference}: the reconciliation lookup failed. Claim retained.",
                claim.Reference);
            throw new MaxioSubscriptionException(
                "The customer request reached Maxio but its outcome is unknown; try again shortly — a later request will reconcile it.", 503, cause);
        }

        await ReleaseClaimAsync(claim, cancellationToken);
        _logger.LogWarning("Customer create did not land: reference {Reference} ({Reason}).", claim.Reference, reason);
        throw new MaxioSubscriptionException(
            "The customer could not be created; Maxio does not show it under this reference.", null, cause);
    }

    private async Task<UserSubscriptionInfo> ResolveSubscriptionConflictAsync(
        MaxioSubscriptionClaim rejectedClaim, Exception cause, CancellationToken cancellationToken)
    {
        // PK refusal on the claim insert: another caller already claimed this (user, plan).
        // The first caller is in flight or already settled — reconcile by the same reference.
        _db.ChangeTracker.Clear();
        var existing = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(c => c.Reference == rejectedClaim.Reference, cancellationToken);
        if (existing is null)
        {
            throw new MaxioSubscriptionException("The subscription claim conflict could not be resolved.", 409, cause);
        }

        var (found, lookupFailed) = await FindSubscriptionByReferenceAsync(existing.Reference, cancellationToken);
        if (found?.Subscription is not null)
        {
            await SettleSubscriptionClaimAsync(existing, found, cancellationToken);
            return MapSubscription(found);
        }

        if (lookupFailed)
        {
            _logger.LogError(
                "Subscription conflict for reference {Reference}: the reconciliation lookup failed; the claim is retained.",
                existing.Reference);
            throw new MaxioSubscriptionException(
                "A subscription for this plan is in an unknown state; try again shortly.", 503, cause);
        }

        if (existing.SubscriptionId is not null)
        {
            throw new MaxioSubscriptionException(
                $"Subscription '{existing.Reference}' no longer exists at Maxio.", 404, cause);
        }

        // Unsettled claim, nothing at the provider yet: the first caller is still in flight.
        throw new MaxioSubscriptionException(
            "A subscription for this plan is already being created; try again shortly.", 409, cause);
    }

    // ---------------------------------------------------------------------
    // Provider lookups used for reconciliation and reads.
    // ---------------------------------------------------------------------

    /// <summary>
    /// FindSubscription re-read by the reference the write carried. Returns the response,
    /// or null with LookupFailed=false on the authoritative 404 (TryGetNoContent — the
    /// reference matches nothing), or null with LookupFailed=true when the lookup itself
    /// could not be completed. A parse failure is never mapped onto a domain absence.
    /// </summary>
    private async Task<(SubscriptionResponse? Subscription, bool LookupFailed)> FindSubscriptionByReferenceAsync(
        string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return (response, false);
        }
        catch (ApiException ex) when ((int)ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return (null, false);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            _logger.LogWarning(ex, "Subscription lookup by reference {Reference} failed with HTTP {Status}.", reference, (int)ex.StatusCode);
            return (null, true);
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Subscription lookup by reference {Reference} could not be completed.", reference);
            return (null, true);
        }
    }

    /// <summary>
    /// ReadCustomerByReference — the same three-state contract as the subscription lookup.
    /// </summary>
    private async Task<(CustomerResponse? Customer, bool LookupFailed)> ReadCustomerOrNullAsync(
        string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return (response, false);
        }
        catch (ApiException ex) when ((int)ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return (null, false);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(ex, "Customer lookup by reference {Reference} failed with HTTP {Status}.", reference, (int)ex.StatusCode);
            return (null, true);
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Customer lookup by reference {Reference} could not be completed.", reference);
            return (null, true);
        }
    }

    // ---------------------------------------------------------------------
    // Claim-store writes: claim → SDK call → record the result.
    // ---------------------------------------------------------------------

    private async Task SettleCustomerClaimAsync(MaxioCustomerClaim claim, int customerId, CancellationToken cancellationToken)
    {
        claim.CustomerId = customerId;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveClaimChangesQuietAsync("customer", claim.Reference, cancellationToken);
    }

    private async Task SettleSubscriptionClaimAsync(MaxioSubscriptionClaim claim, SubscriptionResponse response, CancellationToken cancellationToken)
    {
        var subscription = response.Subscription;
        if (subscription is null)
        {
            return;
        }

        claim.SubscriptionId = subscription.Id;
        claim.State = subscription.State?.Value;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveClaimChangesQuietAsync("subscription", claim.Reference, cancellationToken);
    }

    private async Task ReleaseClaimAsync(MaxioCustomerClaim claim, CancellationToken cancellationToken)
    {
        _db.MaxioCustomerClaims.Remove(claim);
        await SaveClaimChangesQuietAsync("customer", claim.Reference, cancellationToken);
    }

    private async Task ReleaseClaimAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _db.MaxioSubscriptionClaims.Remove(claim);
        await SaveClaimChangesQuietAsync("subscription", claim.Reference, cancellationToken);
    }

    private async Task SaveClaimChangesQuietAsync(string kind, string reference, CancellationToken cancellationToken)
    {
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // The claim-store write is best-effort bookkeeping; Maxio stays the system of
            // record and the next attempt reconciles from the provider.
            _logger.LogWarning(ex, "Failed to record the {Kind} claim state for reference {Reference}.", kind, reference);
        }
    }

    // ---------------------------------------------------------------------
    // Mapping and reference derivation.
    // ---------------------------------------------------------------------

    private UserSubscriptionInfo MapSubscription(SubscriptionResponse response)
    {
        var subscription = response.Subscription!;   // callers guarantee non-null
        return new UserSubscriptionInfo(
            Reference: subscription.Reference,
            SubscriptionId: subscription.Id,
            State: subscription.State?.Value,
            ProductHandle: subscription.Product?.Handle,
            ProductName: subscription.Product?.Name,
            ProductPriceInCents: subscription.ProductPriceInCents,
            CurrentBillingAmountInCents: subscription.CurrentBillingAmountInCents,
            CurrentPeriodStartedAt: subscription.CurrentPeriodStartedAt,
            NextBillingDate: ResolveNextBillingDate(subscription),
            ActivatedAt: subscription.ActivatedAt);
    }

    /// <summary>
    /// Next-billing-date read (plan §6.2): the generated Subscription response model declares
    /// no next_billing_at member, so the grounded read is CurrentPeriodEndsAt (end of the
    /// current period = next renewal). Defensively inspect the extension-data bag for the wire
    /// key first — UNVERIFIED whether live traffic carries it; only live traffic settles it.
    /// </summary>
    private DateTimeOffset? ResolveNextBillingDate(Subscription subscription)
    {
        try
        {
            if (subscription.AdditionalProperties.TryGetElement("next_billing_at", out var element))
            {
                if (element.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(element.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                {
                    return parsed;
                }

                if (element.TryGetDateTimeOffset(out var direct) && direct != default)
                {
                    return direct;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or NotSupportedException)
        {
            _logger.LogDebug(ex, "The next_billing_at extension value on subscription {Id} was not readable; using current_period_ends_at.", subscription.Id);
        }

        return subscription.CurrentPeriodEndsAt;
    }

    /// <summary>
    /// Deterministic, collision-resistant Maxio references derived from the eShopOnWeb
    /// username (the JWT identity) — plan §6.3: customer = eshop-user-{userKey},
    /// subscription = eshop-{userKey}-{productHandle}. The user key is the sanitized username
    /// plus a SHA-256 fragment of the exact username, so two usernames that sanitize alike
    /// (differing only in characters outside the reference alphabet) cannot collide.
    /// </summary>
    private static string BuildCustomerReference(string userName) => $"eshop-user-{UserKey(userName)}";

    private static string BuildSubscriptionReference(string userName, string productHandle) =>
        $"eshop-{UserKey(userName)}-{SanitizeForReference(productHandle)}";

    private static string UserKey(string userName)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userName))).ToLowerInvariant();
        return $"{SanitizeForReference(userName)}-{hash[..10]}";
    }

    private static string SanitizeForReference(string value)
    {
        var builder = new StringBuilder(Math.Min(value.Length, 32) + 1);
        foreach (var ch in value.ToLowerInvariant())
        {
            if (builder.Length >= 32)
            {
                break;
            }

            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '-');
        }

        var result = builder.ToString().Trim('-');
        return result.Length == 0 ? "user" : result;
    }

    /// <summary>
    /// CreateCustomer requires FirstName/LastName/Email. eShopOnWeb usernames in this app are
    /// email addresses, so display names are derived deterministically from the username's
    /// local part — no user profile data is fetched or invented.
    /// </summary>
    private static (string FirstName, string LastName) DeriveName(string userName)
    {
        var localPart = userName.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(parts[0]) : "eShop";
        var lastName = parts.Length > 1 ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(parts[1]) : "User";
        return (firstName, lastName);
    }

    // ---------------------------------------------------------------------
    // Error translation (one ladder, applied identically at every read call site).
    // ---------------------------------------------------------------------

    private static MaxioSubscriptionException TranslateReadFailure(string operation, SdkException ex) => ex switch
    {
        SdkTimeoutException timeout => new MaxioSubscriptionException(
            $"Maxio did not answer the {operation} within {timeout.Timeout}.", null, timeout),
        SdkConnectionException => new MaxioSubscriptionException(
            $"Maxio was unreachable for the {operation}.", null, ex),
        AuthSchemeException => new MaxioSubscriptionException(
            "Maxio credentials are missing or were rejected.", null, ex),
        ResponseDeserializationException deserialization => new MaxioSubscriptionException(
            $"Maxio returned a {operation} response that could not be processed.", (int)deserialization.StatusCode, deserialization),
        _ => new MaxioSubscriptionException($"Maxio {operation} failed.", null, ex)
    };

    private static string DescribeCustomerError(CreateCustomerError error) => error.Match(
        onCustomerErrorResponseModel: model => DescribeCustomerErrors(model.Errors),
        otherwise: raw => $"HTTP {(int)raw.StatusCode}: {Truncate(raw.ReadAsString())}");

    private static string DescribeCustomerErrors(ErrorsCustomerErrorResponse? errors)
    {
        if (errors is null)
        {
            return "unspecified error";
        }

        return errors.Match(
            onCustomerError: customerError => customerError.Customer ?? "customer error",
            onListOfString: list => string.Join("; ", list),
            otherwise: raw => Truncate(raw.GetRawText()));
    }

    private static string Truncate(string value, int maxLength = 500) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";
}