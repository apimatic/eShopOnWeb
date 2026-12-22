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
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The Maxio Advanced Billing boundary for the subscription flow: every SDK call, the
/// local duplicate-prevention claims, and the translation of SDK exceptions into
/// <see cref="MaxioBillingException"/> (one caller-facing failure type, one status
/// mapping, applied identically at every call site).
/// </summary>
public class MaxioSubscriptionService
{
    /// <summary>Page size for the plan listing — the operation's documented maximum.</summary>
    private const int PlansPerPage = 200;

    /// <summary>Backstop so the plan-listing page loop can never run unbounded.</summary>
    private const int PlansMaxPages = 25;

    /// <summary>
    /// Total budget for one endpoint request, however many SDK calls it makes:
    /// per-attempt bounds come from the client's <c>Timeout</c> (20 s); this is the only
    /// bound on the whole call, enforced by the linked cancellation token below.
    /// </summary>
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    /// <summary>A pending claim older than this is treated as abandoned by a crashed request and taken over.</summary>
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _context;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly MaxioSettings _settings;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext context,
        ILogger<MaxioSubscriptionService> logger,
        IOptions<MaxioSettings> settings)
    {
        _client = client;
        _context = context;
        _logger = logger;
        _settings = settings.Value;
    }

    /// <summary>The eShopOnWeb user's Maxio customer reference — deterministic, so an ambiguous create is re-readable.</summary>
    private static string CustomerReference(string userName) => $"eshopweb:{userName}";

    /// <summary>The subscription reference for one user + plan — deterministic, so a double-click claims the same row.</summary>
    private static string SubscriptionReference(string userName, string planHandle) => $"eshopweb:{userName}:{planHandle}";

    private CancellationTokenSource CreateBudget(CancellationToken requestAborted)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(CallBudget);
        return budget;
    }

    /// <summary>True when the request-wide budget fired (as opposed to the caller disconnecting).</summary>
    private static bool BudgetFired(CancellationTokenSource budget, CancellationToken requestAborted) =>
        budget.IsCancellationRequested && !requestAborted.IsCancellationRequested;

    // ------------------------------------------------------------------
    // GET /api/subscription-plans
    // ------------------------------------------------------------------

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        _logger.LogInformation("Listing subscription plans for product family {ProductFamilyHandle}.", _settings.ProductFamilyHandle);
        return await ListPlansInternalAsync(budget, cancellationToken);
    }

    private async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansInternalAsync(CancellationTokenSource budget, CancellationToken requestAborted)
    {
        var plans = new List<SubscriptionPlanDto>();

        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        // The operation accepts the family handle prefixed with "handle:" in place of the numeric id.
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlansPerPage
                    },
                    cancellationToken: budget.Token);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                // Declared 404 arm: the configured family is unknown to the provider — a deployment
                // fault, not a caller fault, so it surfaces as 502 naming the configuration key.
                if (ex.Error.TryGetString(out _))
                {
                    _logger.LogError(ex, "The product family '{ProductFamilyHandle}' (Maxio:ProductFamilyHandle) is unknown to the billing provider.", _settings.ProductFamilyHandle);
                    throw new MaxioBillingException(StatusCodes.Status502BadGateway,
                        $"The billing provider does not know the configured product family '{_settings.ProductFamilyHandle}' (Maxio:ProductFamilyHandle).", null, ex);
                }

                _logger.LogWarning(ex, "Maxio returned {StatusCode} while listing subscription plans.", (int)ex.StatusCode);
                throw new MaxioBillingException(ToCallerStatus(ex.StatusCode), "The billing provider rejected the request while listing subscription plans.", null, ex);
            }
            catch (OperationCanceledException) when (BudgetFired(budget, requestAborted))
            {
                throw new MaxioBillingException(StatusCodes.Status503ServiceUnavailable, "The billing provider did not answer within the request budget.", null);
            }
            catch (ResponseDeserializationException ex)
            {
                throw MapDeserialization(ex, "listing the subscription plans");
            }
            catch (SdkException ex)
            {
                throw MapTransport(ex, "listing the subscription plans");
            }

            foreach (var productResponse in response)
            {
                if (productResponse.Product is { } product)
                {
                    plans.Add(MapPlan(product));
                }
            }

            // Loop to exhaustion: a short or empty page is the end. A full page means another
            // page may exist; the page cap is the backstop, and hitting it is an error, never
            // a silently truncated answer.
            if (response.Count < PlansPerPage)
            {
                return plans;
            }

            if (page >= PlansMaxPages)
            {
                _logger.LogError("The subscription plan listing did not reach its end within {MaxPages} pages.", PlansMaxPages);
                throw new MaxioBillingException(StatusCodes.Status502BadGateway, "The subscription plan list could not be read in full.");
            }
        }
    }

    // ------------------------------------------------------------------
    // POST /api/subscriptions
    // ------------------------------------------------------------------

    public async Task<SubscriptionDto> CreateSubscriptionAsync(string userName, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioBillingException(StatusCodes.Status400BadRequest, "A plan handle is required.");
        }

        using var budget = CreateBudget(cancellationToken);

        // Cross-operation invariant: only plans this application offers — products of the
        // configured family, i.e. exactly what GET /api/subscription-plans returns — may be
        // subscribed to. Validated against a fresh read; the provider is not called otherwise.
        var plans = await ListPlansInternalAsync(budget, cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan?.Handle is null)
        {
            _logger.LogWarning("Subscribe requested for plan handle {PlanHandle}, which is not in product family {ProductFamilyHandle}.", planHandle, _settings.ProductFamilyHandle);
            throw new MaxioBillingException(StatusCodes.Status400BadRequest,
                $"Unknown plan handle '{planHandle}'. Subscribe with a handle returned by GET /api/subscription-plans.");
        }

        var customerId = await EnsureCustomerAsync(userName, budget, cancellationToken);

        // Claim → SDK call → record the result. The claim (primary key = the deterministic
        // reference) is written before any Maxio call, so a double-click is refused by the
        // store instead of reaching the provider twice.
        var reference = SubscriptionReference(userName, plan.Handle);
        var (claim, isClaimOwner) = await ClaimSubscriptionAsync(reference, userName, plan.Handle, budget.Token);

        if (claim.MaxioSubscriptionId is int existingSubscriptionId)
        {
            // Idempotent replay: this user already has the claim; return the existing subscription.
            return await DescribeExistingSubscriptionAsync(claim, existingSubscriptionId, budget, cancellationToken);
        }

        if (!isClaimOwner)
        {
            // Another in-flight request owns the claim: settle read-only, never create twice.
            return await SettleSubscriptionClaimAsync(claim, reference, budget, cancellationToken, inProgressOnMiss: true);
        }

        try
        {
            var created = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    // Fully qualified: this project also declares a CreateSubscriptionRequest
                    // endpoint DTO in the same namespace, and namespace members win over usings.
                    Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            // The customer id is the one the ensure-customer step returned in this
                            // same request — no client-supplied value reaches the provider here.
                            CustomerId = customerId,
                            ProductHandle = plan.Handle,
                            // The app's reference for the subscription: also the reconciliation key.
                            Reference = reference,
                            // The seeded plans are payment-method-not-required, but the site's
                            // default payment collection method is "automatic", which refuses a
                            // signup whose balance has no payment method on file ("No payment
                            // method was on file for the $299.00 balance"). Invoice collection
                            // bills the balance instead of charging a card at signup — the
                            // provider-sanctioned card-less path. "invoice" is the value the
                            // legacy Statements architecture documents; on the current
                            // Relationship Invoicing architecture the provider accepted it and
                            // normalized it to "remittance" (verified against live sandbox).
                            PaymentCollectionMethod = CollectionMethod.Invoice
                        }
                    }
                },
                cancellationToken: budget.Token);

            // Defensive directive (contract sheet, UNVERIFIED): the envelope member is nullable;
            // a 2xx without a usable subscription is treated as an unknown outcome, not success.
            var subscription = created.Subscription;
            if (subscription?.Id is int newSubscriptionId)
            {
                claim.MaxioSubscriptionId = newSubscriptionId;
                claim.State = subscription.State?.Value;
                await _context.SaveChangesAsync(cancellationToken);
                _logger.LogInformation("Created Maxio subscription {MaxioSubscriptionId} (state {State}) for user {UserId} on plan {PlanHandle}.",
                    newSubscriptionId, claim.State, userName, plan.Handle);
                return MapSubscription(subscription);
            }

            _logger.LogError("CreateSubscription returned a body without a subscription id for reference {Reference}.", reference);
            return await SettleSubscriptionClaimAsync(claim, reference, budget, cancellationToken, inProgressOnMiss: false);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            if ((int)ex.StatusCode is >= 400 and < 500)
            {
                // Definitive rejection — including 408/425/429, where the server says it did
                // not process the request: release the claim so a corrected retry can proceed.
                await ReleaseClaimAsync(claim);
                throw MapCreateSubscriptionError(ex);
            }

            // 5xx: the provider answered with a failure, but may still have acted — the
            // outcome is unknown. Settle by reference before reporting anything.
            _logger.LogWarning("CreateSubscription returned {StatusCode} for reference {Reference}; reconciling by reference.", (int)ex.StatusCode, reference);
            return await SettleSubscriptionClaimAsync(claim, reference, budget, cancellationToken, inProgressOnMiss: false);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int?)ex.StatusCode is >= 200 and < 300)
            {
                // A 2xx whose body could not be read: the write may have landed — settle by reference.
                return await SettleSubscriptionClaimAsync(claim, reference, budget, cancellationToken, inProgressOnMiss: false);
            }

            // A non-2xx whose error body could not be read: the provider rejected the request,
            // only the detail was lost. Keep the status; release the claim.
            await ReleaseClaimAsync(claim);
            throw MapDeserialization(ex, "creating the subscription");
        }
        catch (SdkConnectionException ex)
        {
            // Includes SdkTimeoutException: the write may still have landed — settle by reference.
            _logger.LogWarning(ex, "CreateSubscription outcome unknown for reference {Reference}; reconciling by reference.", reference);
            return await SettleSubscriptionClaimAsync(claim, reference, budget, cancellationToken, inProgressOnMiss: false);
        }
        catch (OperationCanceledException ex) when (BudgetFired(budget, cancellationToken))
        {
            // The request budget expired mid-call: same unknown-outcome handling as a dropped connection.
            _logger.LogWarning(ex, "CreateSubscription budget expired for reference {Reference}; reconciling by reference.", reference);
            return await SettleSubscriptionClaimAsync(claim, reference, budget, cancellationToken, inProgressOnMiss: false);
        }
        catch (AuthSchemeException ex)
        {
            // Credentials fault — nothing was sent: release the claim.
            await ReleaseClaimAsync(claim);
            throw MapTransport(ex, "creating the subscription");
        }
    }

    // ------------------------------------------------------------------
    // GET /api/my-subscriptions
    // ------------------------------------------------------------------

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);

        var link = await _context.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserId == userName, budget.Token);
        var customerId = link?.MaxioCustomerId;

        if (customerId is null)
        {
            // No local link (or a pending one): resolve the customer by the deterministic
            // reference. A definitive miss means this user has no Maxio customer — hence no
            // subscriptions. Any other provider failure surfaces as an error, never as a fake
            // empty list.
            var customer = await ReadCustomerByReferenceAsync(CustomerReference(userName), budget.Token);
            if (customer?.Customer?.Id is int resolvedId)
            {
                customerId = resolvedId;
                if (link is not null)
                {
                    link.MaxioCustomerId = resolvedId;
                    await _context.SaveChangesAsync(budget.Token);
                }
            }
        }

        if (customerId is null)
        {
            _logger.LogInformation("No Maxio customer exists yet for user {UserId}; no subscriptions.", userName);
            return Array.Empty<SubscriptionDto>();
        }

        IReadOnlyList<SubscriptionResponse> responses;
        try
        {
            responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: budget.Token);
        }
        catch (OperationCanceledException) when (BudgetFired(budget, cancellationToken))
        {
            throw new MaxioBillingException(StatusCodes.Status503ServiceUnavailable, "The billing provider did not answer within the request budget.");
        }
        catch (ApiException<RawError> ex)
        {
            throw MapRawError(ex, "listing the subscriptions");
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization(ex, "listing the subscriptions");
        }
        catch (SdkException ex)
        {
            throw MapTransport(ex, "listing the subscriptions");
        }

        return responses
            .Select(r => r.Subscription)
            .Where(s => s is not null)
            .Select(s => MapSubscription(s!))
            .ToList();
    }

    // ------------------------------------------------------------------
    // Ensure-customer (idempotent): claim → read → create → reconcile
    // ------------------------------------------------------------------

    private async Task<int> EnsureCustomerAsync(string userName, CancellationTokenSource budget, CancellationToken requestAborted)
    {
        var reference = CustomerReference(userName);
        var (link, isClaimOwner) = await ClaimCustomerAsync(userName, reference, budget.Token);

        if (link.MaxioCustomerId is int linkedId)
        {
            _logger.LogInformation("eShopOnWeb user {UserId} is linked to Maxio customer {MaxioCustomerId}.", userName, linkedId);
            return linkedId;
        }

        if (!isClaimOwner)
        {
            // Another in-flight request owns the claim: settle read-only — never create on a
            // claim we do not own.
            var settled = await ReadCustomerByReferenceAsync(reference, budget.Token);
            if (settled?.Customer?.Id is int settledId)
            {
                link.MaxioCustomerId = settledId;
                await _context.SaveChangesAsync(requestAborted);
                return settledId;
            }

            throw new MaxioBillingException(StatusCodes.Status409Conflict,
                "A billing request for this account is already in progress; try again in a moment.");
        }

        // Claim owner: settle a previous abandoned attempt first, then create.
        var existing = await ReadCustomerByReferenceAsync(reference, budget.Token);
        if (existing?.Customer?.Id is int reconciledId)
        {
            link.MaxioCustomerId = reconciledId;
            await _context.SaveChangesAsync(requestAborted);
            return reconciledId;
        }

        try
        {
            var (firstName, lastName) = SplitDisplayName(userName);
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = userName,
                            // The provider enforces reference uniqueness — the app's customer key.
                            Reference = reference
                        }
                    }
                },
                cancellationToken: budget.Token);

            var customer = created.Customer;
            if (customer?.Id is int newCustomerId)
            {
                link.MaxioCustomerId = newCustomerId;
                await _context.SaveChangesAsync(requestAborted);
                _logger.LogInformation("Created Maxio customer {MaxioCustomerId} for eShopOnWeb user {UserId}.", newCustomerId, userName);
                return newCustomerId;
            }

            // 2xx but no customer id in the envelope: unknown outcome — settle by reference.
            _logger.LogError("CreateCustomer returned a body without a customer id for reference {Reference}.", reference);
            return await SettleCustomerAfterUnknownAsync(link, reference, budget, requestAborted);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            if ((int)ex.StatusCode is >= 400 and < 500)
            {
                // Definitive rejection: the provider refused the call — release the claim so the
                // caller can retry, and surface the provider's own messages.
                await ReleaseClaimAsync(link);
                throw MapCreateCustomerError(ex);
            }

            // 5xx: the provider may still have acted — settle by reference.
            _logger.LogWarning("CreateCustomer returned {StatusCode} for reference {Reference}; reconciling by reference.", (int)ex.StatusCode, reference);
            return await SettleCustomerAfterUnknownAsync(link, reference, budget, requestAborted);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int?)ex.StatusCode is >= 200 and < 300)
            {
                return await SettleCustomerAfterUnknownAsync(link, reference, budget, requestAborted);
            }

            await ReleaseClaimAsync(link);
            throw MapDeserialization(ex, "creating the customer");
        }
        catch (SdkConnectionException ex)
        {
            // Includes SdkTimeoutException: the write may still have landed — settle by reference.
            _logger.LogWarning(ex, "CreateCustomer outcome unknown for reference {Reference}; reconciling by reference.", reference);
            return await SettleCustomerAfterUnknownAsync(link, reference, budget, requestAborted);
        }
        catch (OperationCanceledException ex) when (BudgetFired(budget, requestAborted))
        {
            _logger.LogWarning(ex, "CreateCustomer budget expired for reference {Reference}; reconciling by reference.", reference);
            return await SettleCustomerAfterUnknownAsync(link, reference, budget, requestAborted);
        }
        catch (AuthSchemeException ex)
        {
            // Credentials fault — nothing was sent: release the claim.
            await ReleaseClaimAsync(link);
            throw MapTransport(ex, "creating the customer");
        }
    }

    /// <summary>
    /// Settles a CreateCustomer whose outcome is unknown (transport failure, budget expiry,
    /// unreadable 2xx): re-read by the deterministic reference. A hit records the customer and
    /// succeeds; a definitive miss releases the claim and reports the failure; an unreadable
    /// reconciliation leaves the claim pending for the next attempt to settle.
    /// </summary>
    private async Task<int> SettleCustomerAfterUnknownAsync(MaxioCustomerLink link, string reference, CancellationTokenSource budget, CancellationToken requestAborted)
    {
        CustomerResponse? found;
        try
        {
            found = await ReadCustomerByReferenceAsync(reference, budget.Token);
        }
        catch (MaxioBillingException settleEx)
        {
            throw new MaxioBillingException(StatusCodes.Status503ServiceUnavailable,
                "The billing provider is unreachable; the customer creation outcome is unknown and will be reconciled on the next attempt.", null, settleEx);
        }

        if (found?.Customer?.Id is int foundId)
        {
            link.MaxioCustomerId = foundId;
            await _context.SaveChangesAsync(requestAborted);
            _logger.LogInformation("Reconciled CreateCustomer by reference: customer {MaxioCustomerId}.", foundId);
            return foundId;
        }

        // Definitive miss: the write did not land — release the claim so a retry can proceed.
        await ReleaseClaimAsync(link);
        throw new MaxioBillingException(StatusCodes.Status502BadGateway,
            "The customer could not be created and the billing provider could not confirm it; please retry.");
    }

    // ------------------------------------------------------------------
    // Subscription-claim settlement (non-owner replay, unknown outcomes)
    // ------------------------------------------------------------------

    private async Task<SubscriptionDto> SettleSubscriptionClaimAsync(MaxioSubscriptionClaim claim, string reference, CancellationTokenSource budget, CancellationToken requestAborted, bool inProgressOnMiss)
    {
        SubscriptionResponse? found;
        try
        {
            found = await FindSubscriptionByReferenceAsync(reference, budget.Token);
        }
        catch (MaxioBillingException settleEx)
        {
            // The settlement read itself failed: leave the claim pending; the next attempt settles it.
            throw new MaxioBillingException(StatusCodes.Status503ServiceUnavailable,
                "The billing provider is unreachable; the subscription outcome is unknown and will be reconciled on the next attempt.", null, settleEx);
        }

        if (found?.Subscription is { } subscription && subscription.Id is int foundId)
        {
            claim.MaxioSubscriptionId = foundId;
            claim.State = subscription.State?.Value;
            await _context.SaveChangesAsync(requestAborted);
            _logger.LogInformation("Reconciled CreateSubscription by reference: subscription {MaxioSubscriptionId} (state {State}).", foundId, claim.State);
            return MapSubscription(subscription);
        }

        if (inProgressOnMiss)
        {
            throw new MaxioBillingException(StatusCodes.Status409Conflict,
                "A subscription request for this account is already in progress; try again in a moment.");
        }

        // Definitive miss: the write did not land — release the claim so a retry can proceed.
        await ReleaseClaimAsync(claim);
        throw new MaxioBillingException(StatusCodes.Status502BadGateway,
            "The subscription could not be created and the billing provider could not confirm it; please retry.");
    }

    private async Task<SubscriptionDto> DescribeExistingSubscriptionAsync(MaxioSubscriptionClaim claim, int subscriptionId, CancellationTokenSource budget, CancellationToken requestAborted)
    {
        try
        {
            // Maxio is the system of record: prefer the fresh state, fall back to the recorded one.
            var found = await FindSubscriptionByReferenceAsync(claim.Reference, budget.Token);
            if (found?.Subscription is { } subscription)
            {
                return MapSubscription(subscription);
            }
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning(ex, "Falling back to recorded state for subscription claim {Reference}.", claim.Reference);
        }

        return new SubscriptionDto
        {
            SubscriptionId = subscriptionId,
            Reference = claim.Reference,
            State = claim.State,
            PlanHandle = claim.PlanHandle
        };
    }

    // ------------------------------------------------------------------
    // Reads used for settlement / lookup
    // ------------------------------------------------------------------

    /// <summary>
    /// Reads a customer by reference. Returns null on a definitive miss (404 — the
    /// contract sheet marks the miss status UNVERIFIED; 404 is treated as "no customer",
    /// every other failure is a hard error). Throws <see cref="MaxioBillingException"/> otherwise.
    /// </summary>
    private async Task<CustomerResponse?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw MapRawError(ex, "looking up the customer by reference");
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization(ex, "looking up the customer by reference");
        }
        catch (SdkException ex)
        {
            throw MapTransport(ex, "looking up the customer by reference");
        }
    }

    /// <summary>
    /// Reads a subscription by the app's reference. Returns null on the operation's declared
    /// 404 arm (<see cref="FindSubscriptionError.TryGetNoContent"/>): no subscription with that
    /// reference, i.e. the write did not land. Throws otherwise.
    /// </summary>
    private async Task<SubscriptionResponse?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            _logger.LogWarning(ex, "Maxio returned {StatusCode} while looking up subscription reference {Reference}.", (int)ex.StatusCode, reference);
            throw new MaxioBillingException(ToCallerStatus(ex.StatusCode), "The billing provider could not answer the subscription lookup.", null, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization(ex, "looking up the subscription by reference");
        }
        catch (SdkException ex)
        {
            throw MapTransport(ex, "looking up the subscription by reference");
        }
    }

    // ------------------------------------------------------------------
    // Claims (duplicate prevention) — claim → SDK call → record the result
    // ------------------------------------------------------------------

    private async Task<(MaxioCustomerLink Link, bool IsClaimOwner)> ClaimCustomerAsync(string userName, string reference, CancellationToken cancellationToken)
    {
        var existing = await _context.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserId == userName, cancellationToken);

        if (existing is not null && existing.MaxioCustomerId is null && DateTime.UtcNow - existing.CreatedUtc > StaleClaimAge)
        {
            // The claim owner died mid-flight (or its release failed): take the claim over so a
            // single failure cannot block the user forever. The insert below still races through
            // the store's primary key, so only one taker-over wins.
            _logger.LogWarning("Taking over stale pending customer claim {Reference} (created {CreatedUtc}).", reference, existing.CreatedUtc);
            _context.MaxioCustomerLinks.Remove(existing);
            await _context.SaveChangesAsync(cancellationToken);
            existing = null;
        }

        if (existing is not null)
        {
            return (existing, false);
        }

        var link = new MaxioCustomerLink
        {
            UserId = userName,
            Reference = reference,
            CreatedUtc = DateTime.UtcNow
        };
        _context.MaxioCustomerLinks.Add(link);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            return (link, true);
        }
        catch (Exception ex) when (IsDuplicateClaim(ex))
        {
            // The store refused the duplicate primary key: another caller owns provisioning.
            // SQL Server surfaces this as DbUpdateException; the in-memory provider surfaces
            // the underlying duplicate-key ArgumentException unwrapped — both are caught.
            _context.Entry(link).State = EntityState.Detached;
            var winner = await _context.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserId == userName, cancellationToken)
                ?? throw new MaxioBillingException(StatusCodes.Status500InternalServerError,
                    "The customer claim could not be recorded; please retry.", null, ex);
            return (winner, false);
        }
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool IsClaimOwner)> ClaimSubscriptionAsync(string reference, string userName, string planHandle, CancellationToken cancellationToken)
    {
        var existing = await _context.MaxioSubscriptionClaims.FirstOrDefaultAsync(c => c.Reference == reference, cancellationToken);

        if (existing is not null && existing.MaxioSubscriptionId is null && DateTime.UtcNow - existing.CreatedUtc > StaleClaimAge)
        {
            _logger.LogWarning("Taking over stale pending subscription claim {Reference} (created {CreatedUtc}).", reference, existing.CreatedUtc);
            _context.MaxioSubscriptionClaims.Remove(existing);
            await _context.SaveChangesAsync(cancellationToken);
            existing = null;
        }

        if (existing is not null)
        {
            return (existing, false);
        }

        var claim = new MaxioSubscriptionClaim
        {
            Reference = reference,
            UserId = userName,
            PlanHandle = planHandle,
            CreatedUtc = DateTime.UtcNow
        };
        _context.MaxioSubscriptionClaims.Add(claim);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception ex) when (IsDuplicateClaim(ex))
        {
            // See ClaimCustomerAsync: DbUpdateException on SQL Server, raw duplicate-key
            // ArgumentException from the in-memory provider.
            _context.Entry(claim).State = EntityState.Detached;
            var winner = await _context.MaxioSubscriptionClaims.FirstOrDefaultAsync(c => c.Reference == reference, cancellationToken)
                ?? throw new MaxioBillingException(StatusCodes.Status500InternalServerError,
                    "The subscription claim could not be recorded; please retry.", null, ex);
            return (winner, false);
        }
    }

    /// <summary>
    /// True when the exception is the store refusing a duplicate claim key: the relational
    /// providers wrap it in <see cref="DbUpdateException"/>, while the in-memory provider
    /// lets the underlying duplicate-key <see cref="ArgumentException"/> escape unwrapped.
    /// The catch is scoped to the claim insert's SaveChanges, so nothing else can masquerade.
    /// </summary>
    private static bool IsDuplicateClaim(Exception ex) =>
        ex is DbUpdateException or ArgumentException;

    /// <summary>
    /// Releases a claim after the provider definitively refused the call (or a settlement
    /// confirmed the write did not land), so a corrected retry can proceed. A failed release
    /// is logged, not thrown: the stale-claim takeover above recovers it.
    /// </summary>
    private async Task ReleaseClaimAsync(MaxioCustomerLink link)
    {
        try
        {
            _context.MaxioCustomerLinks.Remove(link);
            await _context.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release customer claim {Reference}; the stale-claim takeover will recover it.", link.Reference);
        }
    }

    private async Task ReleaseClaimAsync(MaxioSubscriptionClaim claim)
    {
        try
        {
            _context.MaxioSubscriptionClaims.Remove(claim);
            await _context.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release subscription claim {Reference}; the stale-claim takeover will recover it.", claim.Reference);
        }
    }

    // ------------------------------------------------------------------
    // Error translation — one ladder, applied identically at every call site
    // ------------------------------------------------------------------

    private static int ToCallerStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.BadRequest => StatusCodes.Status400BadRequest,
        HttpStatusCode.NotFound => StatusCodes.Status404NotFound,
        HttpStatusCode.UnprocessableEntity => StatusCodes.Status422UnprocessableEntity,
        // Provider-side auth/quota — the caller did nothing wrong and cannot fix it:
        HttpStatusCode.Unauthorized => StatusCodes.Status502BadGateway,
        HttpStatusCode.Forbidden => StatusCodes.Status502BadGateway,
        HttpStatusCode.RequestTimeout => StatusCodes.Status503ServiceUnavailable,
        HttpStatusCode.TooManyRequests => StatusCodes.Status503ServiceUnavailable,
        HttpStatusCode.ServiceUnavailable => StatusCodes.Status503ServiceUnavailable,
        _ => (int)status is >= 400 and < 500 ? (int)status : StatusCodes.Status502BadGateway
    };

    private MaxioBillingException MapRawError(ApiException<RawError> ex, string context)
    {
        _logger.LogWarning(ex, "Maxio returned {StatusCode} while {Context}.", (int)ex.StatusCode, context);
        return new MaxioBillingException(ToCallerStatus(ex.StatusCode),
            $"The billing provider rejected the request while {context}.", null, ex);
    }

    private MaxioBillingException MapTransport(Exception ex, string context)
    {
        _logger.LogError(ex, "The Maxio call failed while {Context}.", context);
        return ex is AuthSchemeException
            ? new MaxioBillingException(StatusCodes.Status502BadGateway, "The billing provider credentials are missing or rejected.", null, ex)
            : new MaxioBillingException(StatusCodes.Status503ServiceUnavailable, "The billing provider is unreachable.", null, ex);
    }

    private MaxioBillingException MapDeserialization(ResponseDeserializationException ex, string context)
    {
        _logger.LogError(ex, "Maxio returned a body that could not be processed while {Context}.", context);
        // An unreadable success body is genuinely unknown (5xx); an unreadable error body means
        // the provider rejected the request — keep that status so a retrying caller does not
        // keep retrying something that can never succeed.
        var status = (int?)ex.StatusCode is >= 400 and < 500 ? ToCallerStatus(ex.StatusCode) : StatusCodes.Status502BadGateway;
        return new MaxioBillingException(status, "The billing provider returned a response that could not be processed.", null, ex);
    }

    private MaxioBillingException MapCreateCustomerError(ApiException<CreateCustomerError> ex)
    {
        List<string>? messages = null;
        if (ex.Error.TryGetCustomerErrorResponseModel(out var errorModel) && errorModel?.Errors is { } errors)
        {
            if (errors.TryGetListOfString(out var strings))
            {
                messages = strings.ToList();
            }
            else if (errors.TryGetCustomerError(out var customerError) && !string.IsNullOrWhiteSpace(customerError?.Customer))
            {
                messages = new List<string> { customerError!.Customer };
            }
            else if (errors.TryGetUnknown(out _))
            {
                // Unrecognized error shape: log it, do not put raw provider JSON on the wire.
                _logger.LogWarning("CreateCustomer returned an unrecognized error body (HTTP {Status}).", (int)ex.StatusCode);
            }
        }

        _logger.LogWarning(ex, "Maxio rejected the customer creation with {StatusCode}.", (int)ex.StatusCode);
        return new MaxioBillingException(ToCallerStatus(ex.StatusCode),
            "The billing provider rejected the customer creation.", messages, ex);
    }

    private MaxioBillingException MapCreateSubscriptionError(ApiException<CreateSubscriptionError> ex)
    {
        IReadOnlyList<string>? messages = null;
        if (ex.Error.TryGetErrorListResponseModel(out var errorModel) && errorModel?.Errors is { Count: > 0 } errors)
        {
            messages = errors;
        }

        _logger.LogWarning(ex, "Maxio rejected the subscription creation with {StatusCode}: {Errors}.", (int)ex.StatusCode, messages is null ? "(no detail)" : string.Join("; ", messages));
        return new MaxioBillingException(ToCallerStatus(ex.StatusCode),
            "The billing provider rejected the subscription.", messages, ex);
    }

    // ------------------------------------------------------------------
    // Mapping
    // ------------------------------------------------------------------

    private static SubscriptionPlanDto MapPlan(Product product) => new()
    {
        Id = product.Id ?? 0,
        Name = product.Name,
        Handle = product.Handle,
        PriceInCents = product.PriceInCents ?? 0,
        Price = (product.PriceInCents ?? 0) / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value
    };

    private static SubscriptionDto MapSubscription(Subscription subscription) => new()
    {
        SubscriptionId = subscription.Id ?? 0,
        Reference = subscription.Reference,
        State = subscription.State?.Value,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents ?? 0,
        Price = (subscription.ProductPriceInCents ?? 0) / 100m,
        Currency = subscription.Currency,
        // Next billing date: current_period_ends_at is when the next regularly scheduled
        // attempted charge will occur; next_assessment_at usually tracks it and diverges on retry.
        // Both are surfaced rather than guessing which one the caller means.
        NextBillingDate = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt
    };

    private static (string FirstName, string LastName) SplitDisplayName(string userName)
    {
        var localPart = userName.Split('@')[0].Trim();
        return string.IsNullOrWhiteSpace(localPart)
            ? ("eShop", "Subscriber")
            : (localPart, "Subscriber");
    }
}