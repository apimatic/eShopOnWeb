using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The Maxio Advanced Billing subscription capability, implemented over the seven operations
/// in the integration contract sheet: family/plan listing, find-or-create customer keyed by a
/// deterministic app-supplied reference, enrollment, reference-based reconciliation, and
/// per-customer subscription listing.
/// <para>
/// Duplicate prevention: every write is preceded by a primary-key claim row in
/// <see cref="CatalogContext"/> — the store this codebase already keeps its records in — so a
/// second concurrent caller is refused by the store (DbUpdateException) before any Maxio call
/// is made. Typed provider rejections release the claim; ambiguous failures (connection/timeout/
/// unreadable 2xx) are settled in this class's own catch by re-reading Maxio with the same
/// deterministic reference, never reported as plain failures.
/// </para>
/// </summary>
public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PlanPerPage = 200;          // server-side maximum for per_page
    private const int MaxPlanPages = 50;          // page-loop backstop (never truncate silently)
    private const int MaxClaimAttempts = 3;

    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimWaitTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ClaimPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        UserManager<ApplicationUser> userManager,
        MaxioSettings settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _userManager = userManager;
        _settings = settings;
        _logger = logger;
    }

    // ============================== Public surface ==============================

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyId = await ResolveConfiguredFamilyIdAsync(cancellationToken);

        var plans = new List<SubscriptionPlanDto>();
        var page = 1;
        while (true)
        {
            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await BoundedAsync(
                    c => _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = familyId,
                            Page = page,
                            PerPage = PlanPerPage
                        },
                        cancellationToken: c),
                    cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: message => new MaxioProviderException(
                        $"Maxio could not list the product family's plans: {message}", (int)ex.StatusCode, ex),
                    otherwise: raw => new MaxioProviderException(
                        $"Maxio could not list the product family's plans (HTTP {(int)raw.StatusCode}).",
                        (int)raw.StatusCode, ex));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw TranslateReadFailure("listing plans", ex);
            }

            foreach (var item in response)
            {
                var product = item.Product;
                if (product is null || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlanDto
                {
                    Handle = product.Handle,
                    Name = product.Name,
                    Description = product.Description,
                    PriceInCents = product.PriceInCents,
                    Interval = product.Interval,
                    IntervalUnit = product.IntervalUnit?.Value
                });
            }

            if (response.Count < PlanPerPage)
            {
                break;   // final page — the list is complete
            }

            if (page >= MaxPlanPages)
            {
                // A cut-short list is a wrong answer: throw rather than return partial plans.
                throw new MaxioProviderException(
                    $"Maxio plan listing exceeded the {MaxPlanPages}-page cap; the result would be incomplete.",
                    null, null);
            }

            page++;
        }

        return plans;
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionPlanNotFoundException(planHandle ?? string.Empty);
        }

        // Cross-operation invariant: the submitted handle must be one the configured family's
        // plan listing actually offers — checked before any claim or write.
        var plans = await GetPlansAsync(cancellationToken);
        if (!plans.Any(plan => plan.Handle == planHandle))
        {
            throw new SubscriptionPlanNotFoundException(planHandle);
        }

        var customerId = await EnsureCustomerAsync(userName, cancellationToken);
        return await EnsureSubscriptionAsync(userName, planHandle, customerId, cancellationToken);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var reference = SubscriptionReferences.CustomerReference(userName);

        var claim = await _db.MaxioCustomerClaims
            .AsNoTracking()
            .FirstOrDefaultAsync(customerClaim => customerClaim.UserId == userName, cancellationToken);

        int? customerId = claim?.MaxioCustomerId;

        if (customerId is null)
        {
            // No resolved claim (or no claim at all — the in-memory store resets between runs):
            // re-link through the deterministic reference. Maxio is the system of record.
            customerId = await TryReadCustomerIdAsync(reference, cancellationToken);
            if (customerId is int linkedId && claim is not null)
            {
                await RecordCustomerIdAsync(userName, linkedId, cancellationToken);
            }
        }

        if (customerId is null)
        {
            return Array.Empty<SubscriptionDto>();   // no Maxio customer yet — nothing subscribed
        }

        IReadOnlyList<SubscriptionResponse> response;
        try
        {
            response = await BoundedAsync(
                c => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                    cancellationToken: c),
                cancellationToken);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(
                "Maxio subscription listing failed for customer {CustomerId}: HTTP {StatusCode}.",
                customerId.Value, (int)ex.StatusCode);
            throw new MaxioProviderException(
                $"The Maxio subscription listing failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateReadFailure("listing subscriptions", ex);
        }

        var subscriptions = new List<SubscriptionDto>();
        foreach (var item in response)
        {
            if (item.Subscription is Subscription subscription)
            {
                subscriptions.Add(MapSubscription(subscription));
            }
        }

        return subscriptions;
    }

    // ============================== Customer leg ==============================

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken cancellationToken)
    {
        var reference = SubscriptionReferences.CustomerReference(userName);

        for (var attempt = 1; ; attempt++)
        {
            var existing = await _db.MaxioCustomerClaims
                .AsNoTracking()
                .FirstOrDefaultAsync(customerClaim => customerClaim.UserId == userName, cancellationToken);

            if (existing is null)
            {
                // Claim before the SDK call: the primary key refuses a second concurrent caller
                // (enforced by both the InMemory and SqlServer providers) with a DbUpdateException.
                var claim = new MaxioCustomerClaim
                {
                    UserId = userName,
                    CreatedAtUtc = DateTime.UtcNow,
                    UpdatedAtUtc = DateTime.UtcNow
                };

                try
                {
                    _db.MaxioCustomerClaims.Add(claim);
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException)
                {
                    // Another caller claimed first — drop the rejected entry and re-read their row.
                    _db.Entry(claim).State = EntityState.Detached;
                    if (attempt >= MaxClaimAttempts)
                    {
                        throw new SubscriptionInProgressException(
                            "A customer creation for this account is already in progress; try again shortly.");
                    }

                    continue;
                }

                return await CreateCustomerIfAbsentAsync(userName, reference, claim, cancellationToken);
            }

            if (existing.MaxioCustomerId is int knownCustomerId)
            {
                _logger.LogInformation(
                    "Reusing Maxio customer {CustomerId} for user {UserName}.", knownCustomerId, userName);
                return knownCustomerId;
            }

            // The claim exists but its id is null: the owner is in flight, or its outcome is
            // unknown. Give the owner a bounded chance to settle, then reconcile with Maxio.
            await WaitForClaimOwnerAsync(
                token => _db.MaxioCustomerClaims.AsNoTracking()
                    .Where(customerClaim => customerClaim.UserId == userName)
                    .Select(customerClaim => (int?)customerClaim.MaxioCustomerId)
                    .FirstOrDefaultAsync(token),
                cancellationToken);

            int? reconciledId;
            try
            {
                reconciledId = await TryReadCustomerIdAsync(reference, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(
                    ex, "Maxio customer re-read during claim reconciliation failed for user {UserName}.", userName);
                throw;
            }

            if (reconciledId is int reconciled)
            {
                await RecordCustomerIdAsync(userName, reconciled, cancellationToken);
                _logger.LogInformation(
                    "Maxio customer {CustomerId} found during claim reconciliation for user {UserName}.",
                    reconciled, userName);
                return reconciled;
            }

            // Confirmed absent: the owner never created the customer — release its claim and retry.
            await RemoveCustomerClaimAsync(userName, cancellationToken);
            if (attempt >= MaxClaimAttempts)
            {
                throw new SubscriptionInProgressException(
                    "A customer creation for this account could not be settled; try again shortly.");
            }
        }
    }

    private async Task<int> CreateCustomerIfAbsentAsync(
        string userName, string reference, MaxioCustomerClaim claim, CancellationToken cancellationToken)
    {
        // Reconcile first: an earlier run may have created this customer — Maxio outlives the
        // in-memory claim store, and the deterministic reference finds it.
        var existingId = await TryReadCustomerIdAsync(reference, cancellationToken);
        if (existingId is int foundId)
        {
            await CompleteCustomerClaimAsync(claim, foundId, cancellationToken);
            _logger.LogInformation(
                "Maxio customer {CustomerId} already existed for user {UserName}; reused.", foundId, userName);
            return foundId;
        }

        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email ?? user?.UserName ?? userName;
        var (firstName, lastName) = SplitName(email);

        try
        {
            var created = await BoundedAsync(
                c => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = firstName,
                                LastName = lastName,
                                Email = email,
                                Reference = reference
                            }
                        }
                    },
                    // A write: never SDK-resend — duplicate safety is owned by the claim and
                    // the deterministic reference, not by resends.
                    new RequestOptions { MaxRetries = 0 },
                    c),
                cancellationToken);

            if (created.Customer?.Id is int customerId)
            {
                await CompleteCustomerClaimAsync(claim, customerId, cancellationToken);
                _logger.LogInformation(
                    "Created Maxio customer {CustomerId} for user {UserName}.", customerId, userName);
                return customerId;
            }

            // A 2xx without the required customer member: the outcome is unknown — settle it.
            var settledUnknown = await SettleCustomerWriteAsync(userName, reference, cancellationToken);
            if (settledUnknown is int settledId)
            {
                await CompleteCustomerClaimAsync(claim, settledId, cancellationToken);
                return settledId;
            }

            throw new InvalidOperationException(
                "CreateCustomer returned a success response without a usable customer; outcome unknown.");
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // The provider enforces customer-reference uniqueness, so a 422 usually means the
                // reference already exists — settle by re-reading before deciding.
                var duplicateId = await SettleCustomerWriteAsync(userName, reference, cancellationToken);
                if (duplicateId is int duplicate)
                {
                    await CompleteCustomerClaimAsync(claim, duplicate, cancellationToken);
                    _logger.LogInformation(
                        "Maxio customer {CustomerId} already existed for user {UserName}; reused after 422.",
                        duplicate, userName);
                    return duplicate;
                }
            }

            // The provider refused the call — it did not act; release the claim so the user can retry.
            await ReleaseCustomerClaimAsync(claim, cancellationToken);
            _logger.LogWarning(
                "Maxio rejected CreateCustomer for user {UserName}: HTTP {StatusCode}.",
                userName, (int)ex.StatusCode);
            throw TranslateCreateCustomerError(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and <= 299)
            {
                // Unreadable success body — the create may have landed. Unknown outcome; settle.
                var settled = await SettleCustomerWriteAsync(userName, reference, cancellationToken);
                if (settled is int settledId)
                {
                    await CompleteCustomerClaimAsync(claim, settledId, cancellationToken);
                    _logger.LogInformation(
                        "Maxio customer {CustomerId} confirmed created despite an unreadable response; recorded for user {UserName}.",
                        settledId, userName);
                    return settledId;
                }

                throw new MaxioProviderException(
                    "The billing provider returned a response that could not be processed; the customer creation outcome is unknown.",
                    (int)ex.StatusCode, ex);
            }

            await ReleaseCustomerClaimAsync(claim, cancellationToken);
            throw new MaxioProviderException(
                "The billing provider rejected the request; the error detail could not be read.",
                (int)ex.StatusCode, ex);
        }
        catch (SdkConnectionException ex)
        {
            // The write's outcome is unknown — it may still have landed. Settle by re-reading with
            // the deterministic reference before reporting anything.
            var settled = await SettleCustomerWriteAsync(userName, reference, cancellationToken);
            if (settled is int settledId)
            {
                await CompleteCustomerClaimAsync(claim, settledId, cancellationToken);
                _logger.LogInformation(
                    "Maxio customer {CustomerId} confirmed created despite the connection failure; recorded for user {UserName}.",
                    settledId, userName);
                return settledId;
            }

            // Not found (or the re-read also failed): leave the claim row unresolved — the next
            // attempt re-reads before creating and releases only after a confirmed not-found —
            // and report unknown rather than failure.
            _logger.LogError(
                ex, "Maxio CreateCustomer outcome unknown for user {UserName}; claim left unresolved.", userName);
            throw new MaxioProviderException(
                "The billing provider did not answer; the customer creation outcome is unknown and could not be confirmed absent.",
                null, ex);
        }
        catch (AuthSchemeException ex)
        {
            // Nothing was sent — release the claim.
            await ReleaseCustomerClaimAsync(claim, cancellationToken);
            throw new MaxioProviderException(
                "The billing provider credentials are missing or rejected.", null, ex);
        }
    }

    // ============================== Subscription leg ==============================

    private async Task<SubscriptionDto> EnsureSubscriptionAsync(
        string userName, string planHandle, int customerId, CancellationToken cancellationToken)
    {
        var reference = SubscriptionReferences.SubscriptionReference(userName, planHandle);

        for (var attempt = 1; ; attempt++)
        {
            var existing = await _db.MaxioSubscriptionClaims
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    subscriptionClaim => subscriptionClaim.UserId == userName && subscriptionClaim.PlanHandle == planHandle,
                    cancellationToken);

            if (existing is null)
            {
                // Claim before the SDK call — the composite primary key (UserId, PlanHandle)
                // refuses a second concurrent caller with a DbUpdateException.
                var claim = new MaxioSubscriptionClaim
                {
                    UserId = userName,
                    PlanHandle = planHandle,
                    Reference = reference,
                    CreatedAtUtc = DateTime.UtcNow,
                    UpdatedAtUtc = DateTime.UtcNow
                };

                try
                {
                    _db.MaxioSubscriptionClaims.Add(claim);
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException)
                {
                    _db.Entry(claim).State = EntityState.Detached;
                    if (attempt >= MaxClaimAttempts)
                    {
                        throw new SubscriptionInProgressException(
                            "A subscription request for this plan is already in progress; try again shortly.");
                    }

                    continue;
                }

                return await CreateSubscriptionIfAbsentAsync(
                    userName, planHandle, customerId, reference, claim, cancellationToken);
            }

            if (existing.MaxioSubscriptionId is int knownSubscriptionId)
            {
                // Idempotent return: re-read current state from Maxio by the deterministic reference.
                var subscription = await TryReadSubscriptionAsync(reference, cancellationToken);
                if (subscription is not null)
                {
                    _logger.LogInformation(
                        "Returning existing Maxio subscription {SubscriptionId} for user {UserName} plan {PlanHandle}.",
                        knownSubscriptionId, userName, planHandle);
                    return MapSubscription(subscription);
                }

                // The claimed subscription is gone from Maxio under that reference — release and retry.
                await RemoveSubscriptionClaimAsync(userName, planHandle, cancellationToken);
                if (attempt >= MaxClaimAttempts)
                {
                    throw new SubscriptionInProgressException(
                        "An existing subscription for this plan could not be settled; try again shortly.");
                }

                continue;
            }

            // Claim exists with no id: owner in flight or outcome unknown — bounded wait, then reconcile.
            await WaitForClaimOwnerAsync(
                token => _db.MaxioSubscriptionClaims.AsNoTracking()
                    .Where(subscriptionClaim => subscriptionClaim.UserId == userName && subscriptionClaim.PlanHandle == planHandle)
                    .Select(subscriptionClaim => (int?)subscriptionClaim.MaxioSubscriptionId)
                    .FirstOrDefaultAsync(token),
                cancellationToken);

            var reconciled = await TryReadSubscriptionAsync(reference, cancellationToken);
            if (reconciled is not null)
            {
                await RecordSubscriptionIdAsync(userName, planHandle, reconciled.Id, cancellationToken);
                _logger.LogInformation(
                    "Maxio subscription {SubscriptionId} found during claim reconciliation for user {UserName} plan {PlanHandle}.",
                    reconciled.Id, userName, planHandle);
                return MapSubscription(reconciled);
            }

            await RemoveSubscriptionClaimAsync(userName, planHandle, cancellationToken);
            if (attempt >= MaxClaimAttempts)
            {
                throw new SubscriptionInProgressException(
                    "A subscription request for this plan could not be settled; try again shortly.");
            }
        }
    }

    private async Task<SubscriptionDto> CreateSubscriptionIfAbsentAsync(
        string userName, string planHandle, int customerId, string reference,
        MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        // Reconcile first (Maxio outlives the in-memory claims).
        var existingSubscription = await TryReadSubscriptionAsync(reference, cancellationToken);
        if (existingSubscription is not null)
        {
            await CompleteSubscriptionClaimAsync(claim, existingSubscription, cancellationToken);
            _logger.LogInformation(
                "Maxio subscription {SubscriptionId} already existed for user {UserName} plan {PlanHandle}; reused.",
                existingSubscription.Id, userName, planHandle);
            return MapSubscription(existingSubscription);
        }

        try
        {
            var created = await BoundedAsync(
                c => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                Reference = reference,
                                // The sandbox plans carry no payment method: the initial balance
                                // must be collected by remittance rather than auto-charged, or the
                                // provider rejects the create ("No payment method was on file").
                                PaymentCollectionMethod = CollectionMethod.Remittance
                            }
                        }
                    },
                    // A write: never SDK-resend.
                    new RequestOptions { MaxRetries = 0 },
                    c),
                cancellationToken);

            if (created.Subscription is Subscription subscription)
            {
                await CompleteSubscriptionClaimAsync(claim, subscription, cancellationToken);
                _logger.LogInformation(
                    "Subscribed user {UserName} to plan {PlanHandle} (Maxio subscription {SubscriptionId}, state {State}).",
                    userName, planHandle, subscription.Id, subscription.State?.Value);
                return MapSubscription(subscription);
            }

            var settledUnknown = await SettleSubscriptionWriteAsync(userName, reference, cancellationToken);
            if (settledUnknown is not null)
            {
                await CompleteSubscriptionClaimAsync(claim, settledUnknown, cancellationToken);
                return MapSubscription(settledUnknown);
            }

            throw new InvalidOperationException(
                "CreateSubscription returned a success response without a usable subscription; outcome unknown.");
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            await ReleaseSubscriptionClaimAsync(claim, cancellationToken);
            _logger.LogWarning(
                "Maxio rejected CreateSubscription for user {UserName} plan {PlanHandle}: HTTP {StatusCode}: {Detail}",
                userName, planHandle, (int)ex.StatusCode, DescribeCreateSubscriptionError(ex));
            throw TranslateCreateSubscriptionError(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and <= 299)
            {
                var settled = await SettleSubscriptionWriteAsync(userName, reference, cancellationToken);
                if (settled is not null)
                {
                    await CompleteSubscriptionClaimAsync(claim, settled, cancellationToken);
                    _logger.LogInformation(
                        "Maxio subscription {SubscriptionId} confirmed created despite an unreadable response.", settled.Id);
                    return MapSubscription(settled);
                }

                throw new MaxioProviderException(
                    "The billing provider returned a response that could not be processed; the subscription outcome is unknown.",
                    (int)ex.StatusCode, ex);
            }

            await ReleaseSubscriptionClaimAsync(claim, cancellationToken);
            throw new MaxioProviderException(
                "The billing provider rejected the request; the error detail could not be read.",
                (int)ex.StatusCode, ex);
        }
        catch (SdkConnectionException ex)
        {
            var settled = await SettleSubscriptionWriteAsync(userName, reference, cancellationToken);
            if (settled is not null)
            {
                await CompleteSubscriptionClaimAsync(claim, settled, cancellationToken);
                _logger.LogInformation(
                    "Maxio subscription {SubscriptionId} confirmed created despite the connection failure.", settled.Id);
                return MapSubscription(settled);
            }

            _logger.LogError(
                ex, "Maxio CreateSubscription outcome unknown for user {UserName} plan {PlanHandle}; claim left unresolved.",
                userName, planHandle);
            throw new MaxioProviderException(
                "The billing provider did not answer; the subscription outcome is unknown and could not be confirmed absent.",
                null, ex);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseSubscriptionClaimAsync(claim, cancellationToken);
            throw new MaxioProviderException(
                "The billing provider credentials are missing or rejected.", null, ex);
        }
    }

    // ============================== Maxio reads ==============================

    private async Task<string> ResolveConfiguredFamilyIdAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<ProductFamilyResponse> families;
        try
        {
            families = await BoundedAsync(
                c => _client.ProductFamilies.ListProductFamilies(
                    new ListProductFamiliesRequest(),
                    cancellationToken: c),
                cancellationToken);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio product family listing failed: HTTP {StatusCode}.", (int)ex.StatusCode);
            throw new MaxioProviderException(
                $"The Maxio product family listing failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateReadFailure("listing product families", ex);
        }

        var family = families
            .Select(response => response.ProductFamily)
            .FirstOrDefault(candidate => candidate is not null
                && candidate.Handle == _settings.ProductFamilyHandle
                && candidate.ArchivedAt is null);

        if (family is null || family.Id is null)
        {
            throw new InvalidOperationException(
                $"Maxio:ProductFamilyHandle '{_settings.ProductFamilyHandle}' does not match any product family on the configured Maxio site.");
        }

        return family.Id.Value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Reads a Maxio customer by the deterministic reference. Returns null only when the provider
    /// confirms the reference is absent — the map types no status for this lookup's not-found
    /// case (UNVERIFIED), so 404 is treated as absence and every other error status is a hard
    /// failure. A parse failure is never mapped onto absence.
    /// </summary>
    private async Task<int?> TryReadCustomerIdAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await BoundedAsync(
                c => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: c),
                cancellationToken);

            if (response.Customer?.Id is int customerId)
            {
                return customerId;
            }

            throw new MaxioProviderException(
                "The Maxio customer lookup returned no usable customer.", null, null);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(
                "Maxio customer lookup failed for reference {Reference}: HTTP {StatusCode}.",
                reference, (int)ex.StatusCode);
            throw new MaxioProviderException(
                $"The Maxio customer lookup failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateReadFailure("reading a Maxio customer", ex);
        }
    }

    /// <summary>
    /// Reads a Maxio subscription by the deterministic reference. Returns null only when the
    /// provider confirms absence (404 via TryGetNoContent); any other failure is hard.
    /// </summary>
    private async Task<Subscription?> TryReadSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await BoundedAsync(
                c => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: c),
                cancellationToken);

            if (response.Subscription is Subscription subscription)
            {
                return subscription;
            }

            throw new MaxioProviderException(
                "The Maxio subscription lookup returned no usable subscription.", null, null);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            _logger.LogWarning(
                "Maxio subscription lookup failed for reference {Reference}: HTTP {StatusCode}.",
                reference, (int)ex.StatusCode);
            throw ex.Error.Match(
                onNoContent: _ => new MaxioProviderException(
                    "The Maxio subscription lookup returned no content.", 404, ex),
                otherwise: raw => new MaxioProviderException(
                    $"The Maxio subscription lookup failed (HTTP {(int)raw.StatusCode}).", (int)raw.StatusCode, ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateReadFailure("looking up a Maxio subscription", ex);
        }
    }

    // ============================== Claim-store helpers ==============================

    private async Task CompleteCustomerClaimAsync(MaxioCustomerClaim claim, int customerId, CancellationToken cancellationToken)
    {
        claim.MaxioCustomerId = customerId;
        claim.UpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task CompleteSubscriptionClaimAsync(MaxioSubscriptionClaim claim, Subscription subscription, CancellationToken cancellationToken)
    {
        claim.MaxioSubscriptionId = subscription.Id;
        claim.UpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerClaim claim, CancellationToken cancellationToken)
    {
        _db.MaxioCustomerClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _db.MaxioSubscriptionClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordCustomerIdAsync(string userName, int customerId, CancellationToken cancellationToken)
    {
        var row = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(customerClaim => customerClaim.UserId == userName, cancellationToken);
        if (row is null)
        {
            return;   // claim released meanwhile; Maxio remains the system of record
        }

        row.MaxioCustomerId = customerId;
        row.UpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordSubscriptionIdAsync(string userName, string planHandle, int? subscriptionId, CancellationToken cancellationToken)
    {
        if (subscriptionId is null)
        {
            return;
        }

        var row = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(
            subscriptionClaim => subscriptionClaim.UserId == userName && subscriptionClaim.PlanHandle == planHandle,
            cancellationToken);
        if (row is null)
        {
            return;
        }

        row.MaxioSubscriptionId = subscriptionId;
        row.UpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task RemoveCustomerClaimAsync(string userName, CancellationToken cancellationToken)
    {
        var row = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(customerClaim => customerClaim.UserId == userName, cancellationToken);
        if (row is not null)
        {
            _db.MaxioCustomerClaims.Remove(row);
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task RemoveSubscriptionClaimAsync(string userName, string planHandle, CancellationToken cancellationToken)
    {
        var row = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(
            subscriptionClaim => subscriptionClaim.UserId == userName && subscriptionClaim.PlanHandle == planHandle,
            cancellationToken);
        if (row is not null)
        {
            _db.MaxioSubscriptionClaims.Remove(row);
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Waits (bounded) for another caller's claim to record its result. Returns as soon as the
    /// claim row carries an id, or when the wait cap elapses (the caller then reconciles with
    /// Maxio directly).
    /// </summary>
    private static async Task WaitForClaimOwnerAsync(Func<CancellationToken, Task<int?>> readClaimedId, CancellationToken cancellationToken)
    {
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waitCts.CancelAfter(ClaimWaitTimeout);
        try
        {
            while (true)
            {
                if (await readClaimedId(waitCts.Token) is int)
                {
                    return;   // the owner recorded its result
                }

                await Task.Delay(ClaimPollInterval, waitCts.Token);
            }
        }
        catch (OperationCanceledException)
            when (waitCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The wait cap elapsed with the owner still in flight; the caller reconciles.
        }
    }

    // ============================== Settlement & translation ==============================

    /// <summary>
    /// Settles an ambiguous write failure by re-reading Maxio with the deterministic reference.
    /// Returns the found record, or null when the provider confirms absence or the re-read
    /// itself failed — the caller reports unknown either way.
    /// </summary>
    private async Task<int?> SettleCustomerWriteAsync(string userName, string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await TryReadCustomerIdAsync(reference, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(
                ex, "Maxio customer re-read during settlement failed for user {UserName}.", userName);
            return null;
        }
    }

    private async Task<Subscription?> SettleSubscriptionWriteAsync(string userName, string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await TryReadSubscriptionAsync(reference, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(
                ex, "Maxio subscription re-read during settlement failed for user {UserName}.", userName);
            return null;
        }
    }

    private static MaxioProviderException TranslateReadFailure(string operation, Exception ex) => ex switch
    {
        MaxioProviderException provider => provider,
        ResponseDeserializationException deser => new MaxioProviderException(
            $"The billing provider returned a response that could not be processed while {operation}.",
            (int)deser.StatusCode, deser),
        SdkConnectionException conn => new MaxioProviderException(
            $"The billing provider did not answer while {operation}.", null, conn),
        AuthSchemeException auth => new MaxioProviderException(
            "The billing provider credentials are missing or rejected.", null, auth),
        _ => new MaxioProviderException($"The billing provider request failed while {operation}.", null, ex)
    };

    private static MaxioProviderException TranslateCreateCustomerError(ApiException<CreateCustomerError> ex) =>
        ex.Error.Match(
            onCustomerErrorResponseModel: model => new MaxioProviderException(
                $"Maxio rejected the customer request: {DescribeCustomerErrors(model.Errors)}",
                (int)ex.StatusCode, ex),
            otherwise: raw => new MaxioProviderException(
                $"Maxio rejected the customer request (HTTP {(int)raw.StatusCode}).",
                (int)raw.StatusCode, ex));

    private static MaxioProviderException TranslateCreateSubscriptionError(ApiException<CreateSubscriptionError> ex) =>
        ex.Error.Match(
            onErrorListResponseModel: model => new MaxioProviderException(
                $"Maxio rejected the subscription request: {string.Join("; ", model.Errors)}",
                (int)ex.StatusCode, ex),
            otherwise: raw => new MaxioProviderException(
                $"Maxio rejected the subscription request (HTTP {(int)raw.StatusCode}).",
                (int)raw.StatusCode, ex));

    private static string DescribeCreateSubscriptionError(ApiException<CreateSubscriptionError> ex) =>
        ex.Error.Match(
            onErrorListResponseModel: model => string.Join("; ", model.Errors),
            otherwise: raw => $"HTTP {(int)raw.StatusCode}");

    private static string DescribeCustomerErrors(ErrorsCustomerErrorResponse? errors)
    {
        if (errors is null)
        {
            return "no detail";
        }

        if (errors.TryGetCustomerError(out CustomerError? customerError))
        {
            return customerError?.Customer ?? "customer error";
        }

        if (errors.TryGetListOfString(out IReadOnlyList<string>? messages))
        {
            return string.Join("; ", messages);
        }

        if (errors.TryGetUnknown(out _))
        {
            return "unrecognized error payload";
        }

        return "customer error";
    }

    // ============================== Small helpers ==============================

    private static SubscriptionDto MapSubscription(Subscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents,
        State = subscription.State?.Value,
        // current_period_ends_at is documented as "when the next regularly scheduled attempted
        // charge will occur" — the Subscription model declares no next_billing_at field.
        NextBillingAt = subscription.CurrentPeriodEndsAt,
        CreatedAt = subscription.CreatedAt
    };

    private static (string FirstName, string LastName) SplitName(string email)
    {
        var separator = email.IndexOf('@');
        if (separator > 0 && separator < email.Length - 1)
        {
            return (email[..separator], email[(separator + 1)..]);
        }

        // Degenerate identity (no usable email) — keep both required fields non-empty.
        return (email, email);
    }

    private static async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        // The per-call total budget — the only bound covering the whole call (retries included);
        // options.Timeout bounds a single attempt (set at registration in Program.cs).
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        callCts.CancelAfter(CallBudget);
        return await call(callCts.Token);
    }
}