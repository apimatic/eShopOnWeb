using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Components;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing subscription integration — the billing system of record.
/// <para>
/// Contracts are grounded in the maxio-advanced-billing plugin's SDK map (see
/// maxio-advanced-billing-plan.md at the repo root). Numeric Maxio ids are never persisted
/// (they are reassigned on re-seed); every write is guarded by an app-owned
/// <see cref="SubscriptionClaim"/> primary-key claim and reconciled by the app-generated
/// provider reference when its outcome is unknown.
/// </para>
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PerPage = 200;      // max the request records accept
    private const int MaxPages = 50;      // paging backstop — never trust the provider to stop

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _catalogContext;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly string _productFamilyHandle;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext catalogContext,
        ILogger<MaxioSubscriptionService> logger,
        IOptions<MaxioSettings> options)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _catalogContext = catalogContext ?? throw new ArgumentNullException(nameof(catalogContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _productFamilyHandle = options?.Value?.ProductFamilyHandle
            ?? throw new ArgumentNullException(nameof(options), "Maxio:ProductFamilyHandle is not configured.");
    }

    // ------------------------------------------------------------------
    // GET /api/subscription-plans
    // ------------------------------------------------------------------

    public async Task<MaxioPlansInfo> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = await ResolveProductFamilyAsync(cancellationToken);
        var familyId = family.Id
            ?? throw new MaxioBillingException($"Maxio product family '{_productFamilyHandle}' has no id.", 502);

        var products = await ListAllProductsAsync("handle:" + family.Handle, cancellationToken);
        var components = await ListAllComponentsAsync(familyId, cancellationToken);

        return new MaxioPlansInfo
        {
            ProductFamilyHandle = family.Handle,
            ProductFamilyName = family.Name,
            Plans = products
                .Select(p => p.Product)
                .Where(p => p != null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new MaxioPlanInfo
                {
                    Handle = p!.Handle,
                    Name = p.Name,
                    PriceInCents = p.PriceInCents,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                    TrialPriceInCents = p.TrialPriceInCents,
                    InitialChargeInCents = p.InitialChargeInCents,
                    RequireCreditCard = p.RequireCreditCard,
                    Taxable = p.Taxable,
                })
                .ToList(),
            Components = components
                .Select(c => c.Component)
                .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Handle) && c.Archived != true)
                .Select(c => new MaxioComponentInfo
                {
                    Handle = c!.Handle,
                    Name = c.Name,
                    Kind = c.Kind?.Value,
                    PricePerUnitInCents = c.PricePerUnitInCents,
                    UnitName = c.UnitName,
                })
                .ToList(),
        };
    }

    // ------------------------------------------------------------------
    // POST /api/subscriptions
    // ------------------------------------------------------------------

    public async Task<MaxioSubscriptionInfo> SubscribeAsync(
        string username,
        string? planHandle,
        IReadOnlyList<MaxioComponentSelection>? components,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ArgumentException("A username is required to subscribe.", nameof(username));
        }

        // Cross-operation invariant: the plan/component handles accepted by
        // CreateSubscription must be ones the family's list calls return — re-fetch
        // the lists here and reject anything outside them before any write.
        var plansInfo = await GetPlansAsync(cancellationToken);
        var plan = ResolvePlan(plansInfo, planHandle);
        var selectedComponents = ResolveComponents(plansInfo, components);

        var customerId = await EnsureCustomerAsync(username, cancellationToken);

        var claimKey = $"subscription:{username}:{plan.Handle}";

        try
        {
            return await ClaimAndCreateSubscriptionAsync(
                claimKey, username, plan, customerId, selectedComponents,
                deferInitialBilling: false, cancellationToken);
        }
        catch (MaxioBillingException ex) when (IsSignupPaymentRejection(ex))
        {
            // The configured site charges the plan's initial balance at signup, and this
            // flow rules out card capture. Per the SDK's CreateSubscription model docs, a
            // future next_billing_at creates the subscription with no payment captured —
            // the first charge occurs near that date instead. Retry once, deferred.
            _logger.LogWarning(
                "Subscribe: signup payment required for plan {PlanHandle} (user {Username}) — retrying once with the initial charge deferred (future next_billing_at).",
                plan.Handle, username);
            return await ClaimAndCreateSubscriptionAsync(
                claimKey, username, plan, customerId, selectedComponents,
                deferInitialBilling: true, cancellationToken);
        }
    }

    /// <summary>
    /// True when the provider refused the signup because the customer has no payment method
    /// for the initial balance — the one rejection the deferred-billing retry handles.
    /// </summary>
    private static bool IsSignupPaymentRejection(MaxioBillingException ex) =>
        ex.ProviderStatusCode == 422
        && ex.Message.Contains("payment method", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Claim → SDK call → record the result. The claim is a primary-key insert; the second
    /// concurrent caller's save is refused before it reaches the provider.
    /// </summary>
    private async Task<MaxioSubscriptionInfo> ClaimAndCreateSubscriptionAsync(
        string claimKey,
        string username,
        MaxioPlanInfo plan,
        int customerId,
        List<CreateSubscriptionComponent> selectedComponents,
        bool deferInitialBilling,
        CancellationToken cancellationToken)
    {
        var reference = BuildSubscriptionReference(username, plan.Handle!);
        var claim = new SubscriptionClaim
        {
            ClaimKey = claimKey,
            OwnerUsername = username,
            Reference = reference,
            State = SubscriptionClaim.ClaimedState,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        if (!await TryAddClaimAsync(claim, cancellationToken))
        {
            _logger.LogWarning(
                "Subscribe: claim {ClaimKey} already held for user {Username} — returning the existing subscription.",
                claimKey, username);
            return await LoadClaimedSubscriptionAsync(claimKey, cancellationToken);
        }

        _logger.LogInformation(
            "Subscribe: user {Username} claiming {ClaimKey} (reference {Reference}, plan {PlanHandle}).",
            username, claimKey, reference, plan.Handle);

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
                            Reference = reference,
                            Components = selectedComponents.Count > 0 ? selectedComponents : null,
                            // Per the model docs: with a future next_billing_at, no trial or
                            // initial charge is applied at creation and no payment is captured;
                            // the first charge occurs near this date.
                            NextBillingAt = deferInitialBilling ? DateTimeOffset.UtcNow.AddMonths(1) : null,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            var info = MapSubscription(response);
            await RecordClaimCompletedAsync(claim, info.Id, cancellationToken);
            _logger.LogInformation(
                "Subscribe: user {Username} subscribed — subscription {SubscriptionId}, state {State}, next billing {NextBillingAt}.",
                username, info.Id, info.State, info.NextBillingAt);
            return info;
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            // The provider answered and refused the call: release the claim, surface its message.
            await ReleaseClaimAsync(claim, cancellationToken);
            var detail = DescribeCreateSubscriptionError(ex);
            _logger.LogWarning(ex, "Subscribe: Maxio rejected the subscription for user {Username} (HTTP {Status}): {Detail}.",
                username, (int)ex.StatusCode, detail);
            throw new MaxioBillingException($"Maxio rejected the subscription: {detail}.", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 400)
        {
            // The provider refused the request; only the error detail was lost. Keep the status.
            await ReleaseClaimAsync(claim, cancellationToken);
            throw new MaxioBillingException(
                $"Maxio rejected the subscription (HTTP {(int)ex.StatusCode}; the error detail could not be read).",
                (int)ex.StatusCode, ex);
        }
        catch (AuthSchemeException ex)
        {
            // Nothing was sent — outcome known. Release the claim.
            await ReleaseClaimAsync(claim, cancellationToken);
            throw TransportException("create subscription", ex);
        }
        catch (SdkException ex)
        {
            // Ambiguous write: the request may have landed. Settle it by re-reading with
            // the reference this call sent, before reporting anything.
            return await SettleUnknownSubscriptionAsync(claim, reference, ex, username, cancellationToken);
        }
    }

    // ------------------------------------------------------------------
    // GET /api/my-subscriptions
    // ------------------------------------------------------------------

    public async Task<IReadOnlyList<MaxioSubscriptionInfo>> GetMySubscriptionsAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ArgumentException("A username is required to list subscriptions.", nameof(username));
        }

        var customer = await TryReadCustomerAsync(BuildCustomerReference(username), cancellationToken);
        if (customer?.Customer?.Id == null)
        {
            // No Maxio customer yet — nothing to cut short, nothing subscribed.
            return Array.Empty<MaxioSubscriptionInfo>();
        }

        IReadOnlyList<SubscriptionResponse> subscriptions;
        try
        {
            subscriptions = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Customer.Id.Value },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(ex, "GetMySubscriptions: Maxio rejected the subscription list (HTTP {Status}).", (int)ex.StatusCode);
            throw new MaxioBillingException(
                $"Maxio rejected the subscription list (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new MaxioBillingException(
                $"Maxio returned a subscription list that could not be processed (HTTP {(int)ex.StatusCode}).",
                (int)ex.StatusCode, ex);
        }
        catch (SdkException ex)
        {
            throw TransportException("list customer subscriptions", ex);
        }

        return subscriptions.Select(MapSubscription).ToList();
    }

    // ------------------------------------------------------------------
    // Customer ensure (idempotent per user)
    // ------------------------------------------------------------------

    private async Task<int> EnsureCustomerAsync(string username, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(username);

        // Fast path: the customer already exists (the common case after the first subscribe).
        var existing = await TryReadCustomerAsync(reference, cancellationToken);
        if (existing?.Customer?.Id != null)
        {
            return existing.Customer.Id.Value;
        }

        var claimKey = $"customer:{reference}";
        var claim = new SubscriptionClaim
        {
            ClaimKey = claimKey,
            OwnerUsername = username,
            Reference = reference,
            State = SubscriptionClaim.ClaimedState,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        if (!await TryAddClaimAsync(claim, cancellationToken))
        {
            // Another caller claimed customer creation first — reuse the customer it holds.
            _logger.LogWarning(
                "EnsureCustomer: claim {ClaimKey} already held for user {Username} — reusing the existing customer.",
                claimKey, username);
            var winner = await TryReadCustomerAsync(reference, cancellationToken);
            if (winner?.Customer?.Id != null)
            {
                return winner.Customer.Id.Value;
            }

            throw new MaxioBillingException(
                "Customer creation is already in progress for this user; try again in a moment.", 409);
        }

        try
        {
            var (firstName, lastName) = SplitName(username);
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
                            Reference = reference,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            var id = response.Customer?.Id
                ?? throw new MaxioBillingException("Maxio returned a customer without an id.", 502);
            await RecordClaimCompletedAsync(claim, id, cancellationToken);
            _logger.LogInformation("EnsureCustomer: created Maxio customer {CustomerId} (reference {Reference}) for user {Username}.",
                id, reference, username);
            return id;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            var detail = DescribeCreateCustomerError(ex);
            _logger.LogWarning(ex, "EnsureCustomer: Maxio rejected the customer for user {Username} (HTTP {Status}): {Detail}.",
                username, (int)ex.StatusCode, detail);
            throw new MaxioBillingException($"Maxio rejected the customer: {detail}.", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 400)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw new MaxioBillingException(
                $"Maxio rejected the customer (HTTP {(int)ex.StatusCode}; the error detail could not be read).",
                (int)ex.StatusCode, ex);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw TransportException("create customer", ex);
        }
        catch (SdkException ex)
        {
            // Ambiguous write: settle it by re-reading the customer by the reference this
            // call sent, before reporting anything.
            Customer? found = null;
            var settled = false;
            try
            {
                found = (await TryReadCustomerAsync(reference, cancellationToken))?.Customer;
                settled = true;
            }
            catch (MaxioBillingException)
            {
                // The settle read failed too — the outcome stays unknown; keep the claim.
            }

            if (found?.Id != null)
            {
                await RecordClaimCompletedAsync(claim, found.Id.Value, cancellationToken);
                _logger.LogWarning(
                    "EnsureCustomer: the create-customer call for user {Username} had an unknown outcome; re-read settled it as success (customer {CustomerId}).",
                    username, found.Id);
                return found.Id.Value;
            }

            if (settled)
            {
                // The provider authoritatively has no customer for this reference: settle as failure.
                await ReleaseClaimAsync(claim, cancellationToken);
            }

            throw TransportException("create customer", ex);
        }
    }

    // ------------------------------------------------------------------
    // Family / plan resolution and paging
    // ------------------------------------------------------------------

    private async Task<ProductFamily> ResolveProductFamilyAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<ProductFamilyResponse> families;
        try
        {
            families = await _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(),
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(ex, "ResolveProductFamily: Maxio rejected the family list (HTTP {Status}).", (int)ex.StatusCode);
            throw new MaxioBillingException(
                $"Maxio rejected the product family list (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new MaxioBillingException(
                $"Maxio returned a family list that could not be processed (HTTP {(int)ex.StatusCode}).",
                (int)ex.StatusCode, ex);
        }
        catch (SdkException ex)
        {
            throw TransportException("list product families", ex);
        }

        var family = families
            .Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && f.Handle == _productFamilyHandle)
            ?? throw new MaxioBillingException(
                $"No product family with handle '{_productFamilyHandle}' exists on the configured Maxio site.", 502);

        return family;
    }

    private static MaxioPlanInfo ResolvePlan(MaxioPlansInfo plansInfo, string? planHandle)
    {
        var plans = plansInfo.Plans.Where(p => !string.IsNullOrWhiteSpace(p.Handle)).ToList();
        if (plans.Count == 0)
        {
            throw new MaxioBillingException(
                $"The configured Maxio product family '{plansInfo.ProductFamilyHandle}' has no plans.", 502);
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            // No handle supplied: the family's first available plan is the default target.
            return plans[0];
        }

        return plans.FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new MaxioBillingException(
                $"Unknown plan handle '{planHandle}' for the configured product family.", 400);
    }

    private static List<CreateSubscriptionComponent> ResolveComponents(
        MaxioPlansInfo plansInfo,
        IReadOnlyList<MaxioComponentSelection>? components)
    {
        var resolved = new List<CreateSubscriptionComponent>();
        foreach (var selection in components ?? Array.Empty<MaxioComponentSelection>())
        {
            if (string.IsNullOrWhiteSpace(selection.Handle))
            {
                throw new MaxioBillingException("A component selection is missing its handle.", 400);
            }

            if (!plansInfo.Components.Any(c => c.Handle == selection.Handle))
            {
                throw new MaxioBillingException(
                    $"Unknown component handle '{selection.Handle}' for the configured product family.", 400);
            }

            resolved.Add(new CreateSubscriptionComponent
            {
                ComponentId = selection.Handle,
                Quantity = selection.Quantity > 0 ? selection.Quantity : null,
            });
        }

        return resolved;
    }

    private async Task<IReadOnlyList<ProductResponse>> ListAllProductsAsync(string productFamilyId, CancellationToken cancellationToken)
    {
        var all = new List<ProductResponse>();
        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> batch;
            try
            {
                batch = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = productFamilyId,
                        Page = page,
                        PerPage = PerPage,
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                _logger.LogWarning(ex, "ListAllProducts: Maxio rejected the plan list (HTTP {Status}).", (int)ex.StatusCode);
                throw new MaxioBillingException(
                    $"Maxio rejected the plan list (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw new MaxioBillingException(
                    $"Maxio returned a plan list that could not be processed (HTTP {(int)ex.StatusCode}).",
                    (int)ex.StatusCode, ex);
            }
            catch (SdkException ex)
            {
                throw TransportException("list plans", ex);
            }

            all.AddRange(batch);
            if (batch.Count < PerPage)
            {
                return all;
            }
        }

        // Paging backstop hit — refuse to return a silently truncated list.
        throw new MaxioBillingException("The Maxio plan list exceeded the paging backstop.", 502);
    }

    private async Task<IReadOnlyList<ComponentResponse>> ListAllComponentsAsync(int productFamilyId, CancellationToken cancellationToken)
    {
        var all = new List<ComponentResponse>();
        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ComponentResponse> batch;
            try
            {
                batch = await _client.Components.ListComponentsForProductFamily(
                    new ListComponentsForProductFamilyRequest
                    {
                        ProductFamilyId = productFamilyId,
                        Page = page,
                        PerPage = PerPage,
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<RawError> ex)
            {
                _logger.LogWarning(ex, "ListAllComponents: Maxio rejected the component list (HTTP {Status}).", (int)ex.StatusCode);
                throw new MaxioBillingException(
                    $"Maxio rejected the component list (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw new MaxioBillingException(
                    $"Maxio returned a component list that could not be processed (HTTP {(int)ex.StatusCode}).",
                    (int)ex.StatusCode, ex);
            }
            catch (SdkException ex)
            {
                throw TransportException("list components", ex);
            }

            all.AddRange(batch);
            if (batch.Count < PerPage)
            {
                return all;
            }
        }

        throw new MaxioBillingException("The Maxio component list exceeded the paging backstop.", 502);
    }

    // ------------------------------------------------------------------
    // Reconciliation and claim bookkeeping
    // ------------------------------------------------------------------

    private async Task<MaxioSubscriptionInfo> SettleUnknownSubscriptionAsync(
        SubscriptionClaim claim,
        string reference,
        Exception cause,
        string username,
        CancellationToken cancellationToken)
    {
        MaxioSubscriptionInfo? found = null;
        var settled = false;
        try
        {
            found = await FindSubscriptionOrNullAsync(reference, cancellationToken);
            settled = true;
        }
        catch (MaxioBillingException)
        {
            // The settle read failed too — the outcome stays unknown; keep the claim.
        }

        if (found != null)
        {
            await RecordClaimCompletedAsync(claim, found.Id, cancellationToken);
            _logger.LogWarning(
                "Subscribe: the create-subscription call for user {Username} had an unknown outcome; re-read settled it as success (subscription {SubscriptionId}).",
                username, found.Id);
            return found;
        }

        if (settled)
        {
            // The provider authoritatively has no subscription for this reference: settle as failure.
            await ReleaseClaimAsync(claim, cancellationToken);
        }

        throw TransportException("create subscription", cause);
    }

    private async Task<MaxioSubscriptionInfo> LoadClaimedSubscriptionAsync(string claimKey, CancellationToken cancellationToken)
    {
        var existing = await _catalogContext.SubscriptionClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ClaimKey == claimKey, cancellationToken);

        if (!string.IsNullOrWhiteSpace(existing?.Reference))
        {
            var found = await FindSubscriptionOrNullAsync(existing.Reference!, cancellationToken);
            if (found != null)
            {
                return found;
            }
        }

        // The claim exists but the subscription it points at is not (yet) readable at the
        // provider — the first caller may still be mid-flight. Do not create a second one.
        throw new MaxioBillingException(
            "A subscription request for this plan is already in progress; try again in a moment.", 409);
    }

    private async Task<MaxioSubscriptionInfo?> FindSubscriptionOrNullAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return MapSubscription(response);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null; // 404 — the provider has no subscription for this reference.
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            throw new MaxioBillingException(
                $"Maxio rejected the subscription lookup (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new MaxioBillingException(
                $"Maxio returned a subscription that could not be processed (HTTP {(int)ex.StatusCode}).",
                (int)ex.StatusCode, ex);
        }
        catch (SdkException ex)
        {
            throw TransportException("find subscription", ex);
        }
    }

    private async Task<CustomerResponse?> TryReadCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex) when (ex.Error.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // 404 — no customer for this reference yet.
        }
        catch (ResponseDeserializationException ex)
        {
            throw new MaxioBillingException(
                $"Maxio returned a customer that could not be processed (HTTP {(int)ex.StatusCode}).",
                (int)ex.StatusCode, ex);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(ex, "TryReadCustomer: Maxio rejected the customer read (HTTP {Status}).", (int)ex.StatusCode);
            throw new MaxioBillingException(
                $"Maxio rejected the customer read (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode, ex);
        }
        catch (SdkException ex)
        {
            throw TransportException("read customer", ex);
        }
    }

    /// <summary>
    /// Claims a write slot by inserting the claim row before the provider call is made.
    /// Returns false when the store refuses the second claimant — the claim's primary key
    /// is the refusal mechanism. Relational providers surface the refusal as
    /// <see cref="DbUpdateException"/>; the EF Core in-memory provider (used in this
    /// environment) surfaces the same duplicate-key refusal as a raw
    /// <see cref="ArgumentException"/> from its row dictionary, so both shapes are handled.
    /// The failed entry is detached so later saves on this context do not retry it.
    /// </summary>
    private async Task<bool> TryAddClaimAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _catalogContext.SubscriptionClaims.Add(claim);
        try
        {
            await _catalogContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            Detach(claim);
            return false;
        }
        catch (ArgumentException ex) when (ex.Message.Contains("same key", StringComparison.Ordinal))
        {
            // EF Core in-memory provider: duplicate primary key.
            Detach(claim);
            return false;
        }
    }

    private void Detach(SubscriptionClaim claim)
    {
        try
        {
            _catalogContext.Entry(claim).State = EntityState.Detached;
        }
        catch (InvalidOperationException)
        {
            // The entry is no longer tracked — nothing to detach.
        }
    }

    private async Task RecordClaimCompletedAsync(SubscriptionClaim claim, int? providerId, CancellationToken cancellationToken)
    {
        claim.State = SubscriptionClaim.CompletedState;
        claim.ProviderId = providerId;
        await _catalogContext.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseClaimAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _catalogContext.SubscriptionClaims.Remove(claim);
        await _catalogContext.SaveChangesAsync(cancellationToken);
    }

    // ------------------------------------------------------------------
    // Error conversion (the one ladder) and mapping helpers
    // ------------------------------------------------------------------

    private static MaxioBillingException TransportException(string operation, Exception ex) => ex switch
    {
        SdkTimeoutException timeout => new MaxioBillingException(
            $"Maxio did not respond within {timeout.Timeout} while performing '{operation}'.", 504, timeout),
        SdkConnectionException connection => new MaxioBillingException(
            $"Could not reach Maxio while performing '{operation}'.", 502, connection),
        AuthSchemeException auth => new MaxioBillingException(
            $"Maxio credentials are missing or were rejected while performing '{operation}'.", 502, auth),
        ResponseDeserializationException deserialization => new MaxioBillingException(
            $"Maxio returned a response that could not be processed while performing '{operation}'.",
            (int)deserialization.StatusCode, deserialization),
        _ => new MaxioBillingException(
            $"The Maxio call '{operation}' failed unexpectedly.", 502, ex),
    };

    private static string DescribeCreateSubscriptionError(ApiException<CreateSubscriptionError> ex)
    {
        if (ex.Error.TryGetErrorListResponseModel(out var model) && model.Errors.Count > 0)
        {
            return string.Join("; ", model.Errors);
        }

        return $"HTTP {(int)ex.StatusCode}";
    }

    private static string DescribeCreateCustomerError(ApiException<CreateCustomerError> ex)
    {
        if (ex.Error.TryGetCustomerErrorResponseModel(out var model)
            && model.Errors?.TryGetListOfString(out var messages) == true
            && messages.Count > 0)
        {
            return string.Join("; ", messages);
        }

        return $"HTTP {(int)ex.StatusCode}";
    }

    private static MaxioSubscriptionInfo MapSubscription(SubscriptionResponse response)
    {
        var subscription = response.Subscription;
        return new MaxioSubscriptionInfo
        {
            Id = subscription?.Id,
            State = subscription?.State?.Value,
            Reference = subscription?.Reference,
            PlanHandle = subscription?.Product?.Handle,
            PlanName = subscription?.Product?.Name,
            PriceInCents = subscription?.ProductPriceInCents,
            Currency = subscription?.Currency,
            // The generated subscription model declares no next-billing field; the model
            // documents current_period_ends_at as "when the next regularly scheduled
            // attempted charge will occur" — the next-billing date.
            NextBillingAt = subscription?.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription?.NextAssessmentAt,
            CreatedAt = subscription?.CreatedAt,
            ActivatedAt = subscription?.ActivatedAt,
        };
    }

    // ------------------------------------------------------------------
    // Identity → reference derivation (app-side; deterministic per user)
    // ------------------------------------------------------------------

    private static string BuildCustomerReference(string username) => "eshop-" + Sanitize(username);

    /// <summary>
    /// Per-attempt unique: carries a fresh short GUID so a later legitimate re-subscribe is
    /// not reconciled against an older attempt's reference.
    /// </summary>
    private static string BuildSubscriptionReference(string username, string planHandle) =>
        $"eshop-sub-{Guid.NewGuid().ToString("N")[..8]}-{Sanitize(username)}-{Sanitize(planHandle)}";

    /// <summary>
    /// Lower-cases and maps every character outside [a-z0-9-_] to '-', so the reference is
    /// safe for the provider's reference field whatever the username looks like.
    /// </summary>
    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value.ToLowerInvariant())
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-');
        }

        return builder.ToString();
    }

    private static (string First, string Last) SplitName(string username)
    {
        var localPart = username.Split('@')[0];
        var parts = localPart.Split('.', 2);
        return parts.Length == 2 ? (parts[0], parts[1]) : (localPart, localPart);
    }
}