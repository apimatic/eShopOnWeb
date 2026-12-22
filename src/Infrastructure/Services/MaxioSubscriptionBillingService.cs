using System;
using System.Collections.Concurrent;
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
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Services;

/// <summary>
/// Maxio Advanced Billing implementation of <see cref="ISubscriptionBillingService"/>.
///
/// Duplicate prevention: both provider writes (CreateCustomer, CreateSubscription) are preceded by a
/// claim row in this application's own store whose PRIMARY KEY is the claim — the store refuses a
/// second caller before any provider call is made (primary keys are enforced by the in-memory
/// provider and by SQL Server alike; unique indexes are not enforced in-memory). In-process
/// concurrency for one user is additionally serialized by a per-user semaphore. On a provider
/// refusal the claim is released; on an indeterminate write the outcome is settled by re-reading
/// the deterministic reference we sent, and a claim that can never be settled is taken over once
/// it ages past <see cref="ClaimStalenessWindow"/>.
///
/// Error posture: every SDK failure is translated to a caller-safe <see cref="SubscriptionBillingException"/>
/// (provider 4xx keeps its status; transport/credential/deserialization failures are 502-class).
/// Request bodies (PII: name/email) are never logged; the SDK's LogRequestBody stays off.
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Page size for the two paged list reads (server maximum for both).</summary>
    private const int PerPage = 200;

    /// <summary>Backstop for the page loops — a capped result would be silently truncated, so we throw instead.</summary>
    private const int MaxPages = 50;

    /// <summary>Total budget for one service operation (the SDK's per-attempt timeout bounds a single attempt).</summary>
    private static readonly TimeSpan TotalCallBudget = TimeSpan.FromSeconds(90);

    /// <summary>A claim older than this whose owner never settled it may be taken over after a provider re-read misses.</summary>
    private static readonly TimeSpan ClaimStalenessWindow = TimeSpan.FromMinutes(5);

    /// <summary>In-process serialization of subscribe requests per user (double-click safety net behind the store claim).</summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly CatalogContext _dbContext;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        MaxioOptions options,
        CatalogContext dbContext,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _options = options;
        _dbContext = dbContext;
        _logger = logger;
    }

    // ============================== Public API ==============================

    public async Task<IReadOnlyList<SubscriptionPlanInfo>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TotalCallBudget);
        var ct = budget.Token;

        var products = await ListFamilyProductsAsync(familyHandle, ct);
        var plans = new List<SubscriptionPlanInfo>();
        foreach (var product in products)
        {
            var pricePoints = await ListPricePointsAsync(product, ct);
            plans.Add(new SubscriptionPlanInfo(
                product.Id,
                product.Handle,
                product.Name,
                product.Description,
                pricePoints.Where(pp => pp.ArchivedAt is null).Select(ToPlanPricePoint).ToList()));
        }

        _logger.LogInformation("Listed {Count} subscription plan(s) from product family '{Family}'.", plans.Count, familyHandle);
        return plans;
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string username,
        string? productHandle,
        string? productPricePointHandle = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new SubscriptionBillingException("A caller identity is required to subscribe.", 401);

        if (string.IsNullOrWhiteSpace(productHandle))
            return new SubscriptionEnrollmentResult(
                SubscriptionEnrollmentStatus.InvalidPlan,
                "A product handle (plan) is required. List the available plans with GET /api/subscription-plans and pass one as productHandle.",
                null,
                null);

        // Serialize subscribe requests for this user in-process so a double-click cannot race the claim.
        var gate = UserLocks.GetOrAdd(username, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TotalCallBudget);
            var ct = budget.Token;

            var familyHandle = RequireProductFamilyHandle();

            // CROSS-OPERATION INVARIANT: the plan must be one this application offers — a product of
            // the configured family. Re-read the family's product set before claiming or creating anything.
            var familyProducts = await ListFamilyProductsAsync(familyHandle, ct);
            var plan = familyProducts.FirstOrDefault(
                p => string.Equals(p.Handle, productHandle, StringComparison.OrdinalIgnoreCase));
            if (plan is null)
                return new SubscriptionEnrollmentResult(
                    SubscriptionEnrollmentStatus.InvalidPlan,
                    $"Unknown or archived plan '{productHandle}'. Available plans are the products of product family '{familyHandle}'.",
                    null,
                    null);

            var profile = await EnsureCustomerAsync(username, ct);
            if (profile is null)
                return new SubscriptionEnrollmentResult(
                    SubscriptionEnrollmentStatus.InProgress,
                    "An enrollment for this user is already in progress; retry shortly.",
                    null,
                    null);

            return await EnrollAsync(username, productHandle, productPricePointHandle, profile, ct);
        }
        catch (SubscriptionBillingException ex)
        {
            // Every provider-facing failure of a subscribe request becomes one reportable outcome.
            return new SubscriptionEnrollmentResult(
                SubscriptionEnrollmentStatus.Failed, ex.Message, ex.ProviderStatusCode, null);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The total budget elapsed (the caller's own cancellation passes through untouched).
            return new SubscriptionEnrollmentResult(
                SubscriptionEnrollmentStatus.Failed,
                "The billing provider did not answer within the allowed time budget; retry the request.",
                504,
                null);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetMySubscriptionsAsync(string username, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new SubscriptionBillingException("A caller identity is required to list subscriptions.", 401);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TotalCallBudget);
        var ct = budget.Token;

        var profile = await _dbContext.UserBillingProfiles.FirstOrDefaultAsync(p => p.UserId == username, ct);
        int? customerId = profile is { Status: SubscriptionClaimStatus.Active } ? profile.MaxioCustomerId : null;

        if (customerId is null)
        {
            // Re-link: the local store can lose the profile (it is ephemeral when the app runs on the
            // in-memory provider) while the Maxio customer persists. The reference is deterministic,
            // so a re-read by reference finds the customer and re-links without creating a duplicate.
            var customer = await TryReadCustomerByReferenceAsync(CustomerReferenceFor(username), ct);
            if (customer?.Id is null)
                return Array.Empty<SubscriptionInfo>();

            customerId = customer.Id;
            if (profile is null)
            {
                profile = new UserBillingProfile(username, CustomerReferenceFor(username));
                _dbContext.UserBillingProfiles.Add(profile);
                try
                {
                    await _dbContext.SaveChangesAsync(ct);
                }
                catch (DbUpdateException ex)
                {
                    _dbContext.Entry(profile).State = EntityState.Detached;
                    profile = await _dbContext.UserBillingProfiles.FirstOrDefaultAsync(p => p.UserId == username, ct);
                    if (profile is null)
                        throw new SubscriptionBillingException("The re-linked billing profile could not be persisted; retry.", 500, ex);
                }
            }

            profile.MarkActive(customerId.Value);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Re-linked Maxio customer {CustomerId} to user {UserId}.", customerId.Value, username);
        }

        var response = await Guarded(
            token => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: token),
            "ListCustomerSubscriptions",
            ct);

        return response.Where(r => r.Subscription is not null).Select(r => ToInfo(r.Subscription!)).ToList();
    }

    // ============================== Customer (claim → call → record) ==============================

    /// <summary>
    /// Ensures the user's Maxio customer exists. Returns the settled profile, or null when another
    /// request is settling it right now (the caller reports InProgress). Throws on provider failure.
    /// </summary>
    private async Task<UserBillingProfile?> EnsureCustomerAsync(string username, CancellationToken ct)
    {
        var reference = CustomerReferenceFor(username);
        var profile = await _dbContext.UserBillingProfiles.FirstOrDefaultAsync(p => p.UserId == username, ct);
        var claimedByUs = false;

        if (profile is null)
        {
            profile = new UserBillingProfile(username, reference);
            _dbContext.UserBillingProfiles.Add(profile);
            try
            {
                // CLAIM — written before the provider call; the PK refusal is what stops a second creator.
                await _dbContext.SaveChangesAsync(ct);
                claimedByUs = true;
                _logger.LogInformation("Claimed Maxio customer creation for user {UserId} (reference {Reference}).", username, reference);
            }
            catch (DbUpdateException ex)
            {
                // PK conflict: another request or instance already holds this user's claim.
                _dbContext.Entry(profile).State = EntityState.Detached;
                profile = await _dbContext.UserBillingProfiles.FirstOrDefaultAsync(p => p.UserId == username, ct);
                if (profile is null)
                    throw new SubscriptionBillingException("The billing claim for this user could not be established; retry.", 500, ex);
                _logger.LogInformation("The Maxio customer claim for user {UserId} is already held; settling from provider state.", username);
            }
        }

        if (profile.Status == SubscriptionClaimStatus.Active && profile.MaxioCustomerId is not null)
            return profile;

        // Claimed but unsettled: settle from provider state (re-link after store loss, or a race we lost).
        var found = await TryReadCustomerByReferenceAsync(profile.MaxioReference, ct);
        if (found?.Id is not null)
        {
            profile.MarkActive(found.Id.Value);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Linked existing Maxio customer {CustomerId} to user {UserId}.", found.Id.Value, username);
            return profile;
        }
        if (found is not null)
            throw new SubscriptionBillingException($"The billing provider returned a customer without an id for reference {profile.MaxioReference}.", 502);

        // The provider holds no customer for this reference: create one if we own the claim
        // (just inserted, or a stale claim we are taking over). Otherwise it is in flight elsewhere.
        var stale = DateTimeOffset.UtcNow - profile.ClaimedAt > ClaimStalenessWindow;
        if (!claimedByUs && !stale)
            return null;
        if (stale && !claimedByUs)
        {
            profile.TakeOver();
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogWarning("Took over a stale Maxio customer claim for user {UserId}.", username);
        }

        return await CreateCustomerAsync(profile, username, ct);
    }

    private async Task<UserBillingProfile> CreateCustomerAsync(UserBillingProfile profile, string username, CancellationToken ct)
    {
        var (firstName, lastName) = NamePartsFor(username);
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
                            Email = username,
                            Reference = profile.MaxioReference,
                        },
                    },
                },
                cancellationToken: ct);

            var customerId = response.Customer.Id;
            if (customerId is null)
                return await SettleUnknownCustomerOutcomeAsync(profile, username, null, ct);

            profile.MarkActive(customerId.Value);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Maxio customer {CustomerId} is ready for user {UserId}.", customerId.Value, username);
            return profile;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = ex.Error.Match(
                onCustomerErrorResponseModel: model => DescribeCustomerErrors(model.Errors),
                otherwise: raw => $"HTTP {(int)raw.StatusCode}");
            _logger.LogWarning("Maxio rejected CreateCustomer for user {UserId} (HTTP {Status}): {Detail}", username, (int)ex.StatusCode, detail);

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // One customer per reference is guaranteed by the provider: a 422 may be a
                // duplicate-reference race with another instance that created the customer
                // between our lookup and this call. Settle by re-reading the reference.
                Customer? raced = null;
                try
                {
                    raced = await TryReadCustomerByReferenceAsync(profile.MaxioReference, ct);
                }
                catch (SubscriptionBillingException)
                {
                    // The re-read could not complete; report the original rejection below.
                }

                if (raced?.Id is not null)
                {
                    profile.MarkActive(raced.Id.Value);
                    await _dbContext.SaveChangesAsync(ct);
                    _logger.LogInformation("Settled a duplicate-reference CreateCustomer: adopted customer {CustomerId}.", raced.Id.Value);
                    return profile;
                }
                if (raced is not null)
                    throw new SubscriptionBillingException($"The billing provider returned a customer without an id for reference {profile.MaxioReference}.", 502);
            }

            // The provider refused the call: release the claim so a corrected retry can proceed.
            await ReleaseCustomerClaimAsync(profile, ct);
            throw new SubscriptionBillingException($"The billing provider rejected the customer creation: {detail}", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
                return await SettleUnknownCustomerOutcomeAsync(profile, username, ex, ct);

            _logger.LogError(ex, "Maxio CreateCustomer returned an unreadable error body (HTTP {Status}).", (int)ex.StatusCode);
            await ReleaseCustomerClaimAsync(profile, ct);
            throw new SubscriptionBillingException("The billing provider rejected the request, but the error detail was unreadable.", (int)ex.StatusCode, ex);
        }
        catch (AuthSchemeException ex)
        {
            // Nothing was sent — safe to release. (Startup fail-fast makes this a deployment fault.)
            _logger.LogError(ex, "Maxio credentials are missing or rejected (CreateCustomer).");
            await ReleaseCustomerClaimAsync(profile, ct);
            throw new SubscriptionBillingException("The billing provider credentials are missing or rejected.", 502, ex);
        }
        catch (SdkException ex)
        {
            // Connection or timeout on a write: the customer may still have landed — settle by re-reading.
            _logger.LogError(ex, "Maxio CreateCustomer call failed for user {UserId} with an indeterminate outcome.", username);
            return await SettleUnknownCustomerOutcomeAsync(profile, username, ex, ct);
        }
    }

    /// <summary>Settles an indeterminate CreateCustomer by re-reading the reference we sent.</summary>
    private async Task<UserBillingProfile> SettleUnknownCustomerOutcomeAsync(UserBillingProfile profile, string username, Exception? cause, CancellationToken ct)
    {
        Customer? found = null;
        var reReadOk = true;
        try
        {
            found = await TryReadCustomerByReferenceAsync(profile.MaxioReference, ct);
        }
        catch (SubscriptionBillingException ex)
        {
            reReadOk = false;
            _logger.LogWarning(ex, "The customer reconciliation lookup failed for reference {Reference}.", profile.MaxioReference);
        }

        if (reReadOk && found?.Id is not null)
        {
            profile.MarkActive(found.Id.Value);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Settled an indeterminate CreateCustomer: adopted customer {CustomerId}.", found.Id.Value);
            return profile;
        }

        if (reReadOk)
        {
            // The provider says the customer does not exist: the write did not land. Release and report.
            await ReleaseCustomerClaimAsync(profile, ct);
            throw new SubscriptionBillingException("The billing provider could not be reached and the customer was not created; retry the request.", 502, cause);
        }

        // Outcome still unknown: keep the claim — a later attempt re-settles or takes it over.
        throw new SubscriptionBillingException("The billing provider could not be reached and the customer outcome could not be confirmed; a later attempt will reconcile it.", 502, cause);
    }

    private async Task<Customer?> TryReadCustomerByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // No customer for this reference yet. Any other error status is a real failure (below).
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw new SubscriptionBillingException(
                $"The billing provider could not look up customer reference {reference} (HTTP {(int)ex.StatusCode}).",
                (int)ex.StatusCode, ex);
        }
        catch (SdkException ex)
        {
            throw new SubscriptionBillingException("The billing provider could not complete the customer lookup.", null, ex);
        }
    }

    private async Task ReleaseCustomerClaimAsync(UserBillingProfile profile, CancellationToken ct)
    {
        _dbContext.UserBillingProfiles.Remove(profile);
        try
        {
            await _dbContext.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release the billing claim for user {UserId}.", profile.UserId);
        }
    }

    // ============================== Subscription enrollment ==============================

    private async Task<SubscriptionEnrollmentResult> EnrollAsync(
        string username,
        string productHandle,
        string? productPricePointHandle,
        UserBillingProfile profile,
        CancellationToken ct)
    {
        var claimKey = $"{username}:{productHandle}";
        var claim = await _dbContext.SubscriptionClaims.FirstOrDefaultAsync(c => c.ClaimKey == claimKey, ct);
        var claimedByUs = false;

        if (claim is null)
        {
            claim = new SubscriptionClaim(claimKey, username, productHandle, SubscriptionReferenceFor(username, productHandle));
            _dbContext.SubscriptionClaims.Add(claim);
            try
            {
                // CLAIM — written before the provider call; the PK refusal is what stops a second enrollee.
                await _dbContext.SaveChangesAsync(ct);
                claimedByUs = true;
                _logger.LogInformation("Claimed enrollment of user {UserId} in plan '{ProductHandle}'.", username, productHandle);
            }
            catch (DbUpdateException ex)
            {
                _dbContext.Entry(claim).State = EntityState.Detached;
                claim = await _dbContext.SubscriptionClaims.FirstOrDefaultAsync(c => c.ClaimKey == claimKey, ct);
                if (claim is null)
                    throw new SubscriptionBillingException("The enrollment claim for this user and plan could not be established; retry.", 500, ex);
                _logger.LogInformation("The enrollment claim {ClaimKey} is already held; settling from provider state.", claimKey);
            }
        }

        if (claim.Status == SubscriptionClaimStatus.Active && claim.MaxioSubscriptionId is not null)
        {
            var info = await DescribeSubscriptionAsync(claim, ct);
            return new SubscriptionEnrollmentResult(SubscriptionEnrollmentStatus.AlreadyEnrolled, null, null, info);
        }

        // Claimed but unsettled: the deterministic reference lets us settle from provider state.
        var existing = await TryFindSubscriptionAsync(claim.Reference, ct);
        if (existing?.Id is not null)
        {
            AdoptClaim(claim, existing);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Settled an enrollment from provider state: subscription {SubscriptionId}.", existing.Id.Value);
            return new SubscriptionEnrollmentResult(SubscriptionEnrollmentStatus.AlreadyEnrolled, null, null, ToInfo(existing));
        }
        if (existing is not null)
            throw new SubscriptionBillingException($"The billing provider returned a subscription without an id for reference {claim.Reference}.", 502);

        var stale = DateTimeOffset.UtcNow - claim.ClaimedAt > ClaimStalenessWindow;
        if (!claimedByUs && !stale)
            return new SubscriptionEnrollmentResult(
                SubscriptionEnrollmentStatus.InProgress,
                "An enrollment request for this plan is already in progress; retry shortly.",
                null,
                null);
        if (stale && !claimedByUs)
        {
            claim.TakeOver();
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogWarning("Took over a stale enrollment claim {ClaimKey}.", claim.ClaimKey);
        }

        try
        {
            var body = new CreateSubscription
            {
                ProductHandle = productHandle,
                // CROSS-OPERATION INVARIANT: the customer is the one THIS app created/stored for the
                // caller — never a value from the request body.
                CustomerReference = profile.MaxioReference,
                // The reference is generated and stored on the claim row before the call; it is the
                // key used to reconcile the write if its outcome becomes indeterminate.
                Reference = claim.Reference,
                // Optional; null omits the member and the plan's default price point applies.
                ProductPricePointHandle = string.IsNullOrWhiteSpace(productPricePointHandle) ? null : productPricePointHandle,
                // Billing policy: this integration captures no card (the task scopes it out — no
                // payment capture / 3-DS). A subscription whose first balance is due immediately is
                // otherwise rejected when no payment method is on file, so collection runs through
                // the provider's invoice method: the subscription activates immediately, the initial
                // balance is invoiced, and nothing is deferred into a de-facto trial (the plans have
                // none). Per the request model's docs the valid options differ by site architecture
                // (legacy: invoice/automatic; Relationship Invoicing: remittance/automatic/prepaid).
                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice,
            };

            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = body } },
                cancellationToken: ct);

            var subscription = response.Subscription;
            if (subscription?.Id is null)
                return await SettleUnknownSubscriptionOutcomeAsync(claim, username, null, ct);

            AdoptClaim(claim, subscription);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Maxio subscription {SubscriptionId} created for user {UserId}, plan '{ProductHandle}'.", subscription.Id.Value, username, productHandle);
            return new SubscriptionEnrollmentResult(SubscriptionEnrollmentStatus.Created, null, null, ToInfo(subscription));
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = ex.Error.Match(
                onErrorListResponseModel: model => model.Errors.Count > 0 ? string.Join("; ", model.Errors) : $"HTTP {(int)ex.StatusCode}",
                otherwise: raw => $"HTTP {(int)raw.StatusCode}");
            _logger.LogWarning("Maxio rejected CreateSubscription for user {UserId}, plan '{ProductHandle}' (HTTP {Status}): {Detail}", username, productHandle, (int)ex.StatusCode, detail);

            // The provider refused the call: release the claim so a corrected retry can proceed.
            await ReleaseSubscriptionClaimAsync(claim, ct);
            throw new SubscriptionBillingException($"The billing provider rejected the subscription: {detail}", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
                return await SettleUnknownSubscriptionOutcomeAsync(claim, username, ex, ct);

            _logger.LogError(ex, "Maxio CreateSubscription returned an unreadable error body (HTTP {Status}).", (int)ex.StatusCode);
            await ReleaseSubscriptionClaimAsync(claim, ct);
            throw new SubscriptionBillingException("The billing provider rejected the request, but the error detail was unreadable.", (int)ex.StatusCode, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or rejected (CreateSubscription).");
            await ReleaseSubscriptionClaimAsync(claim, ct);
            throw new SubscriptionBillingException("The billing provider credentials are missing or rejected.", 502, ex);
        }
        catch (SdkException ex)
        {
            // Connection or timeout on a write: the subscription may still have landed — settle by re-reading.
            _logger.LogError(ex, "Maxio CreateSubscription call failed for user {UserId}, plan '{ProductHandle}' with an indeterminate outcome.", username, productHandle);
            return await SettleUnknownSubscriptionOutcomeAsync(claim, username, ex, ct);
        }
    }

    /// <summary>Settles an indeterminate CreateSubscription by re-reading the reference stored on the claim.</summary>
    private async Task<SubscriptionEnrollmentResult> SettleUnknownSubscriptionOutcomeAsync(SubscriptionClaim claim, string username, Exception? cause, CancellationToken ct)
    {
        Subscription? found = null;
        var reReadOk = true;
        try
        {
            found = await TryFindSubscriptionAsync(claim.Reference, ct);
        }
        catch (SubscriptionBillingException ex)
        {
            reReadOk = false;
            _logger.LogWarning(ex, "The subscription reconciliation lookup failed for reference {Reference}.", claim.Reference);
        }

        if (reReadOk && found?.Id is not null)
        {
            AdoptClaim(claim, found);
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Settled an indeterminate CreateSubscription: adopted subscription {SubscriptionId}.", found.Id.Value);
            return new SubscriptionEnrollmentResult(
                SubscriptionEnrollmentStatus.AlreadyEnrolled,
                "The enrollment was reconciled from the billing provider after an indeterminate response.",
                null,
                ToInfo(found));
        }

        if (reReadOk)
        {
            await ReleaseSubscriptionClaimAsync(claim, ct);
            throw new SubscriptionBillingException("The billing provider could not be reached and the subscription was not created; retry the request.", 502, cause);
        }

        // Outcome still unknown: keep the claim — the next attempt (after the staleness window) settles it.
        throw new SubscriptionBillingException("The billing provider could not be reached and the subscription outcome could not be confirmed; a later attempt will reconcile it.", 502, cause);
    }

    private async Task<Subscription?> TryFindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            // No subscription under this reference yet.
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            throw new SubscriptionBillingException(
                $"The billing provider could not look up subscription reference {reference} (HTTP {(int)ex.StatusCode}).",
                (int)ex.StatusCode, ex);
        }
        catch (SdkException ex)
        {
            throw new SubscriptionBillingException("The billing provider could not complete the subscription lookup.", null, ex);
        }
    }

    private async Task<SubscriptionInfo> DescribeSubscriptionAsync(SubscriptionClaim claim, CancellationToken ct)
    {
        if (claim.MaxioSubscriptionId is int subscriptionId)
        {
            try
            {
                var response = await Guarded(
                    token => _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: token),
                    "ReadSubscription",
                    ct);
                var fresh = response.Subscription;
                if (fresh?.Id is not null)
                {
                    AdoptClaim(claim, fresh);
                    await _dbContext.SaveChangesAsync(ct);
                    return ToInfo(fresh);
                }
            }
            catch (SubscriptionBillingException ex)
            {
                _logger.LogWarning(ex, "Could not refresh subscription {SubscriptionId}; reporting cached state.", subscriptionId);
            }
        }

        return new SubscriptionInfo(
            claim.MaxioSubscriptionId,
            claim.Reference,
            claim.State,
            claim.ProductPriceInCents,
            claim.CurrentPeriodEndsAt,
            claim.CreatedAt,
            claim.ProductHandle,
            null);
    }

    private async Task ReleaseSubscriptionClaimAsync(SubscriptionClaim claim, CancellationToken ct)
    {
        _dbContext.SubscriptionClaims.Remove(claim);
        try
        {
            await _dbContext.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release the enrollment claim {ClaimKey}.", claim.ClaimKey);
        }
    }

    // ============================== Paged reads ==============================

    private async Task<IReadOnlyList<Product>> ListFamilyProductsAsync(string familyHandle, CancellationToken ct)
    {
        // The family is addressed by its stable handle ("handle:" form); numeric ids are reassigned on re-seed.
        var familyId = "handle:" + familyHandle;
        var products = new List<Product>();
        var page = 1;
        while (true)
        {
            var response = await Guarded(
                token => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = familyId, Page = page, PerPage = PerPage }, cancellationToken: token),
                "ListProductsForProductFamily",
                ct);

            foreach (var item in response)
            {
                var product = item.Product;
                if (product.Handle is not null && product.ArchivedAt is null)
                    products.Add(product);
            }

            // Short page = end. The count is taken BEFORE the archived filter so filtering cannot
            // masquerade as the end of the list.
            if (response.Count < PerPage) break;
            if (++page > MaxPages)
                throw new SubscriptionBillingException($"Listing products of family '{familyHandle}' exceeded the {MaxPages}-page cap; the answer would be truncated.", 502);
        }
        return products;
    }

    private async Task<IReadOnlyList<ProductPricePoint>> ListPricePointsAsync(Product product, CancellationToken ct)
    {
        // The product is addressed by the numeric id carried on the family-listing response we just
        // fetched (fresh, so no stale-id risk within the request). A handle would have to be
        // "handle:"-prefixed per the request record's docs — kept as the fallback.
        var productId = product.Id is int id
            ? (MaxioAdvancedBilling.Models.AnyOf.ProductId)id
            : "handle:" + product.Handle;

        var pricePoints = new List<ProductPricePoint>();
        var page = 1;
        while (true)
        {
            var response = await Guarded(
                token => _client.ProductPricePoints.ListProductPricePoints(
                    new ListProductPricePointsRequest { ProductId = productId, Page = page, PerPage = PerPage }, cancellationToken: token),
                "ListProductPricePoints",
                ct);

            var batch = response.PricePoints;
            pricePoints.AddRange(batch);

            if (batch.Count < PerPage) break;
            if (++page > MaxPages)
                throw new SubscriptionBillingException($"Listing price points of product '{product.Handle}' exceeded the {MaxPages}-page cap; the answer would be truncated.", 502);
        }
        return pricePoints;
    }

    // ============================== Shared error ladder (reads) ==============================

    /// <summary>
    /// The single catch ladder for read operations: typed error first, then raw, then the
    /// SdkException leaves — every failure leaves as a caller-safe SubscriptionBillingException.
    /// SDK/framework messages never travel on the wire; provider 4xx detail may (it describes the caller's input).
    /// </summary>
    private async Task<T> Guarded<T>(Func<CancellationToken, Task<T>> call, string operation, CancellationToken ct)
    {
        try
        {
            return await call(ct);
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            throw ex.Error.Match(
                onString: body => new SubscriptionBillingException($"The billing provider reported for {operation}: {body}", 404, ex),
                otherwise: raw => new SubscriptionBillingException($"The billing provider rejected {operation} (HTTP {(int)raw.StatusCode}).", (int)raw.StatusCode, ex));
        }
        catch (ApiException<RawError> ex)
        {
            var detail = (int)ex.StatusCode is >= 400 and < 500 ? $": {Truncate(ex.Error.ReadAsString())}" : ".";
            throw new SubscriptionBillingException($"The billing provider rejected {operation} (HTTP {(int)ex.StatusCode}){detail}", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new SubscriptionBillingException($"The billing provider returned a response that could not be processed for {operation}.", (int)ex.StatusCode, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new SubscriptionBillingException($"The billing provider did not answer {operation} within {ex.Timeout}.", 502, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new SubscriptionBillingException($"The billing provider is unreachable for {operation}.", 502, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new SubscriptionBillingException($"The billing provider credentials are missing or rejected for {operation}.", 502, ex);
        }
    }

    // ============================== Mapping & references ==============================

    private string RequireProductFamilyHandle()
    {
        var handle = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionBillingException("Maxio:ProductFamilyHandle is not configured.", 500);
        return handle!;
    }

    private static SubscriptionPlanPricePointInfo ToPlanPricePoint(ProductPricePoint pricePoint) =>
        new(pricePoint.Id, pricePoint.Handle, pricePoint.Name, pricePoint.PriceInCents, pricePoint.Interval, pricePoint.IntervalUnit?.Value, pricePoint.Type?.Value);

    private static SubscriptionInfo ToInfo(Subscription subscription) =>
        new(subscription.Id,
            subscription.Reference,
            subscription.State?.Value,
            subscription.ProductPriceInCents,
            subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt,
            subscription.Product?.Handle,
            subscription.Product?.Name);

    private static void AdoptClaim(SubscriptionClaim claim, Subscription subscription) =>
        claim.Adopt(
            subscription.Id!.Value,
            subscription.State?.Value,
            subscription.ProductPriceInCents,
            subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt);

    /// <summary>Stable, app-generated Maxio customer reference derived from the username (survives store loss).</summary>
    internal static string CustomerReferenceFor(string username) =>
        "eshop-cust-" + ShortHash(username, 16);

    /// <summary>Deterministic Maxio subscription reference for (user, plan) — the reconciliation key.</summary>
    internal static string SubscriptionReferenceFor(string username, string productHandle) =>
        $"eshop-sub-{ShortHash(username + ":" + productHandle, 12)}-{SanitizeHandle(productHandle)}";

    private static string ShortHash(string value, int hexChars)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash, 0, hexChars / 2).ToLowerInvariant();
    }

    private static string SanitizeHandle(string handle)
    {
        var cleaned = new string(handle.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray());
        return cleaned.Length == 0 ? "plan" : cleaned;
    }

    private static (string FirstName, string LastName) NamePartsFor(string username)
    {
        var local = username.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : local;
        var last = parts.Length > 1 ? parts[1] : "eShop";
        return (first, last);
    }

    private static string DescribeCustomerErrors(ErrorsCustomerErrorResponse? errors)
    {
        if (errors is null)
            return "customer validation failed";
        return errors.Match(
            onCustomerError: customerError => $"customer: {customerError.Customer}",
            onListOfString: list => string.Join("; ", list),
            otherwise: raw => raw.ToString());
    }

    private static string Truncate(string? value, int max = 500)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "(empty body)";
        value = value.Replace('\r', ' ').Replace('\n', ' ');
        return value.Length <= max ? value : value.Substring(0, max) + "...";
    }
}