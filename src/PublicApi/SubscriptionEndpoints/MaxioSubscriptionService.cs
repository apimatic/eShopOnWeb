using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The Maxio Advanced Billing integration boundary for eShopOnWeb subscriptions.
/// Every SDK call goes through this service: it owns the error ladder (SDK exceptions are
/// converted to <see cref="MaxioProviderException"/> with a caller-safe message and status),
/// the per-operation total time budget, the duplicate-prevention claims (saved BEFORE each
/// write, released when the provider refuses, settled by re-read when the outcome is
/// ambiguous) and the deterministic references that make the flow idempotent.
/// </summary>
public class MaxioSubscriptionService
{
    /// <summary>
    /// Total budget for one endpoint operation (several SDK calls inside). Per-attempt bounds
    /// come from the client options; this token bounds the sum, which is what the caller
    /// experiences. Linked to the request's own cancellation so a disconnected client stops
    /// the outbound work.
    /// </summary>
    private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(45);

    private const int PlansPerPage = 100;
    private const int MaxPlanWalkPages = 20;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly SubscriptionContext _db;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        MaxioSettings settings,
        SubscriptionContext db,
        IHttpContextAccessor httpContextAccessor,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _db = db;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    /// <summary>Result of a subscribe operation: the subscription and whether it already existed.</summary>
    public record SubscriptionResult(SubscriptionDto Subscription, bool AlreadyExisted);

    // ───────────────────────────────────────────── Public operations

    /// <summary>
    /// Lists the subscription plans offered by the configured Maxio product family.
    /// Walks the family's product pages under a safety cap; <c>IsTruncated</c> tells the
    /// caller the answer was cut short (there is no total-count field in the response).
    /// </summary>
    public async Task<(IReadOnlyList<SubscriptionPlanDto> Plans, bool IsTruncated)> GetSubscriptionPlansAsync(
        CancellationToken cancellationToken = default)
    {
        using var budget = CreateOperationBudget(cancellationToken);
        var (products, isTruncated) = await WalkPlansAsync(budget.Token);
        var plans = products.Select(MapPlan).ToList();
        return (plans, isTruncated);
    }

    /// <summary>
    /// Ensures a Maxio customer exists for the JWT caller (idempotent), then subscribes them
    /// to the named plan. The caller's plan handle is validated against the family's offerable
    /// plan set before any write; the customer and subscription references are deterministic,
    /// so a double-click never creates two customers or two subscriptions.
    /// </summary>
    public async Task<SubscriptionResult> SubscribeAsync(string? planHandle, CancellationToken cancellationToken = default)
    {
        var username = RequireCallerUsername();
        using var budget = CreateOperationBudget(cancellationToken);
        var ct = budget.Token;

        var (products, _) = await WalkPlansAsync(ct);

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioProviderException(StatusCodes.Status400BadRequest,
                $"A plan handle is required. Available plans: {DescribeAvailablePlans(products)}");
        }

        // CROSS-OPERATION INVARIANT: the plan handle must be one the configured family offers.
        var plan = products.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan?.Handle is null)
        {
            throw new MaxioProviderException(StatusCodes.Status400BadRequest,
                $"Plan '{planHandle}' is not an available subscription plan. Available plans: {DescribeAvailablePlans(products)}");
        }

        var customerReference = DeriveCustomerReference(username);
        var customer = await EnsureCustomerAsync(username, customerReference, ct);
        if (customer.Id is null)
        {
            throw new MaxioProviderException(StatusCodes.Status502BadGateway,
                "The Maxio customer response did not include a customer id.");
        }

        // CROSS-OPERATION INVARIANT: the subscription reference is deterministic from values
        // this application already holds, so FindSubscription can find exactly this write.
        var subscriptionReference = DeriveSubscriptionReference(customerReference, plan.Handle);
        return await CreateSubscriptionAsync(customer, plan.Handle, subscriptionReference, ct);
    }

    /// <summary>
    /// Lists the caller's subscriptions. A caller without a Maxio customer yet has no
    /// subscriptions — an empty list, not an error.
    /// </summary>
    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(CancellationToken cancellationToken = default)
    {
        var username = RequireCallerUsername();
        using var budget = CreateOperationBudget(cancellationToken);
        var ct = budget.Token;

        var customer = await TryReadCustomerByReferenceAsync(DeriveCustomerReference(username), ct);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        if (customer.Id is null)
        {
            throw new MaxioProviderException(StatusCodes.Status502BadGateway,
                "The Maxio customer response did not include a customer id.");
        }

        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value },
                cancellationToken: ct);

            var subscriptions = new List<SubscriptionDto>();
            foreach (var item in response)
            {
                if (item.Subscription is null)
                {
                    _logger.LogWarning("Skipped a Maxio subscription entry that carried no subscription payload.");
                    continue;
                }

                subscriptions.Add(MapSubscription(item.Subscription));
            }

            return subscriptions;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(ex, "Maxio failed to list subscriptions for customer {CustomerId} (HTTP {Status}).",
                customer.Id.Value, (int)ex.StatusCode);
            throw MapProviderRejection(ex.StatusCode, "listing subscriptions", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response while listing subscriptions.");
            throw new MaxioProviderException(StatusCodes.Status502BadGateway,
                "The Maxio billing provider returned a response that could not be processed.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Could not reach Maxio while listing subscriptions.");
            throw new MaxioProviderException(StatusCodes.Status502BadGateway,
                "Could not reach the Maxio billing provider.", ex);
        }
    }

    // ───────────────────────────────────────────── Plans walk

    /// <summary>
    /// Walks the configured product family's pages. Stops when a page returns fewer than
    /// PerPage items; the safety page cap bounds the loop independently of the provider, and
    /// hitting the cap sets IsTruncated — the partial fact travels in the result, not just a log.
    /// </summary>
    private async Task<(IReadOnlyList<Product> Products, bool IsTruncated)> WalkPlansAsync(CancellationToken ct)
    {
        var products = new List<Product>();
        var page = 1;
        var isTruncated = false;

        while (true)
        {
            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        // Documented form: the family's handle prefixed with "handle:" — keeps
                        // numeric IDs out of the code entirely.
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlansPerPage
                    },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                _logger.LogWarning(ex, "Maxio product-family error while listing plans (HTTP {Status}).", (int)ex.StatusCode);
                var (status, message) = ex.Error.Match(
                    onString: _ => (StatusCodes.Status404NotFound,
                        $"The configured Maxio product family '{_settings.ProductFamilyHandle}' was not found."),
                    otherwise: raw => MapProviderRejectionTuple(raw.StatusCode, "listing subscription plans"));
                throw new MaxioProviderException(status, message, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(ex, "Maxio returned an unreadable response while listing plans.");
                throw new MaxioProviderException(StatusCodes.Status502BadGateway,
                    "The Maxio billing provider returned a response that could not be processed.", ex);
            }
            catch (SdkException ex)
            {
                _logger.LogError(ex, "Could not reach Maxio while listing plans.");
                throw new MaxioProviderException(StatusCodes.Status502BadGateway,
                    "Could not reach the Maxio billing provider.", ex);
            }

            foreach (var item in response)
            {
                if (item.Product is not null)
                {
                    products.Add(item.Product);
                }
            }

            if (response.Count < PlansPerPage)
            {
                break;
            }

            page++;
            if (page > MaxPlanWalkPages)
            {
                _logger.LogWarning(
                    "The product-family plan walk hit the {MaxPages}-page safety cap; the plan list is truncated.",
                    MaxPlanWalkPages);
                isTruncated = true;
                break;
            }
        }

        return (products, isTruncated);
    }

    // ───────────────────────────────────────────── Customer resolution (idempotent)

    /// <summary>
    /// Reads the caller's Maxio customer, creating it only when a documented 404-absent proves
    /// it does not exist. A primary-key claim is saved BEFORE the create so a concurrent second
    /// caller is refused by the store; ambiguous outcomes are settled by re-reading by reference.
    /// </summary>
    private async Task<Customer> EnsureCustomerAsync(string username, string customerReference, CancellationToken ct)
    {
        var existing = await TryReadCustomerByReferenceAsync(customerReference, ct);
        if (existing is not null)
        {
            _logger.LogInformation("Maxio customer {CustomerId} already exists for reference {Reference}.",
                existing.Id, customerReference);
            return existing;
        }

        if (!await TryClaimCustomerAsync(customerReference, ct))
        {
            // The store refused our claim: another caller is creating (or created) this customer.
            var raced = await TryReadCustomerByReferenceAsync(customerReference, ct);
            if (raced is not null)
            {
                return raced;
            }

            throw new DuplicateException(
                "A billing customer for this account is already being created. Please retry shortly.");
        }

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            // Identity usernames in this app are email addresses; both required
                            // name members are derived deterministically from them.
                            FirstName = "eShop",
                            LastName = username,
                            Email = username,
                            Reference = customerReference
                        }
                    }
                },
                cancellationToken: ct);

            var customer = response.Customer;
            await RecordCustomerResultAsync(customerReference, customer.Id, ct);
            _logger.LogInformation("Created Maxio customer {CustomerId} for reference {Reference}.",
                customer.Id, customerReference);
            return customer;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            // The provider answered: release the claim so a corrected retry can proceed.
            await ReleaseCustomerClaimAsync(customerReference, ct);
            var (status, message) = ex.Error.Match(
                onCustomerErrorResponseModel: model => (StatusCodes.Status422UnprocessableEntity,
                    $"The billing provider rejected the customer creation: {DescribeCustomerError(model)}"),
                otherwise: raw => MapProviderRejectionTuple(raw.StatusCode, "customer creation"));

            // Reconcile: the rejection may be a duplicate-reference conflict that raced past the
            // claim (the API documents reference uniqueness), or any error may follow a write that
            // nonetheless landed. A re-read settles it; absence keeps the error.
            var raced = await TryReadCustomerByReferenceAsync(customerReference, ct);
            if (raced is not null)
            {
                _logger.LogInformation(
                    "Customer creation for {Reference} was rejected (HTTP {Status}) but the customer exists; returning it.",
                    customerReference, (int)ex.StatusCode);
                return raced;
            }

            throw new MaxioProviderException(status, message, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int?)ex.StatusCode >= 400)
            {
                await ReleaseCustomerClaimAsync(customerReference, ct);
                throw MapProviderRejection(ex.StatusCode, "customer creation", ex);
            }

            // A 2xx body we cannot read: the write may have landed — settle by re-read.
            return await SettleCustomerAsync(customerReference, ct, ex);
        }
        catch (SdkConnectionException ex)
        {
            // Covers SdkTimeoutException (its leaf): the write may still have landed.
            return await SettleCustomerAsync(customerReference, ct, ex);
        }
    }

    /// <summary>
    /// UNKNOWN OUTCOMES settlement for CreateCustomer, inside the failing write's own catch:
    /// re-read by the reference the failed call carried. Found → record and return it. Still
    /// absent → release the claim and report the failure. Re-read itself failed → keep the claim
    /// (the outcome stays unsettled) and report 503.
    /// </summary>
    private async Task<Customer> SettleCustomerAsync(string customerReference, CancellationToken ct, Exception cause)
    {
        _logger.LogWarning(cause,
            "Customer creation outcome unknown for {Reference}; settling by re-read.", customerReference);
        try
        {
            var found = await TryReadCustomerByReferenceAsync(customerReference, ct);
            if (found is not null)
            {
                await RecordCustomerResultAsync(customerReference, found.Id, ct);
                _logger.LogInformation(
                    "Settled unknown customer creation for {Reference}: found customer {CustomerId}.",
                    customerReference, found.Id);
                return found;
            }
        }
        catch (MaxioProviderException settleEx)
        {
            _logger.LogError(settleEx,
                "The settlement re-read failed for {Reference}; the claim remains until the outcome is known.",
                customerReference);
            throw new MaxioProviderException(StatusCodes.Status503ServiceUnavailable,
                "The Maxio billing provider could not be reached and the customer creation could not be confirmed. Please retry shortly.",
                cause);
        }

        await ReleaseCustomerClaimAsync(customerReference, ct);
        throw new MaxioProviderException(StatusCodes.Status503ServiceUnavailable,
            "The Maxio billing provider could not confirm the customer creation. Please retry shortly.", cause);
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
        catch (ApiException<RawError> ex)
        {
            if ((int?)ex.StatusCode == StatusCodes.Status404NotFound)
            {
                // UNVERIFIED miss status — defensive directive: 404 means "no customer yet";
                // ANY other error status is a failure, never a fall-through to create.
                return null;
            }

            _logger.LogWarning(ex, "Maxio customer lookup by reference {Reference} failed (HTTP {Status}).",
                reference, (int)ex.StatusCode);
            throw MapProviderRejection(ex.StatusCode, "customer lookup", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // Never map a parse failure onto a domain absence.
            _logger.LogError(ex, "Maxio returned an unreadable response for customer lookup {Reference}.", reference);
            throw new MaxioProviderException(StatusCodes.Status502BadGateway,
                "The Maxio billing provider returned a response that could not be processed.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Could not reach Maxio for customer lookup {Reference}.", reference);
            throw new MaxioProviderException(StatusCodes.Status502BadGateway,
                "Could not reach the Maxio billing provider.", ex);
        }
    }

    // ───────────────────────────────────────────── Subscription creation

    private async Task<SubscriptionResult> CreateSubscriptionAsync(
        Customer customer, string planHandle, string subscriptionReference, CancellationToken ct)
    {
        // Pre-check by deterministic reference: an existing subscription is returned as-is,
        // with its actual state surfaced — a hit never implies "active".
        var existing = await TryFindSubscriptionAsync(subscriptionReference, ct);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Subscription {Reference} already exists (state {State}); returning it.",
                subscriptionReference, existing.State?.Value);
            return new SubscriptionResult(MapSubscription(existing), AlreadyExisted: true);
        }

        if (!await TryClaimSubscriptionAsync(subscriptionReference, ct))
        {
            var raced = await TryFindSubscriptionAsync(subscriptionReference, ct);
            if (raced is not null)
            {
                return new SubscriptionResult(MapSubscription(raced), AlreadyExisted: true);
            }

            throw new DuplicateException(
                "A subscription request for this plan is already in progress. Please retry shortly.");
        }

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    // Fully qualified: this namespace declares its own CreateSubscriptionRequest
                    // (the endpoint's body record), which would otherwise shadow the SDK model.
                    Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            // The resolved customer's id only — a caller-supplied customer id is
                            // never accepted. The deterministic reference is the reconciliation key.
                            CustomerId = customer.Id,
                            ProductHandle = planHandle,
                            Reference = subscriptionReference,
                            // This flow never captures a card: the plans are seeded with payment
                            // method not required. The default (automatic) collection was rejected
                            // live with "No payment method was on file for the balance"; the member
                            // doc lists "invoice" as the valid Statements-Architecture collection
                            // method that bills without a payment profile on file.
                            PaymentCollectionMethod = CollectionMethod.Invoice
                        }
                    }
                },
                cancellationToken: ct);

            if (response.Subscription is null)
            {
                // A 2xx with no subscription payload: the write may have landed — settle by re-read.
                return await SettleSubscriptionAsync(subscriptionReference, ct, null);
            }

            await RecordSubscriptionResultAsync(subscriptionReference, response.Subscription, ct);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state {State}) for reference {Reference}.",
                response.Subscription.Id, response.Subscription.State?.Value, subscriptionReference);
            return new SubscriptionResult(MapSubscription(response.Subscription), AlreadyExisted: false);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            // The provider answered: release the claim so a corrected retry can proceed.
            await ReleaseSubscriptionClaimAsync(subscriptionReference, ct);
            var (status, message) = ex.Error.Match(
                onErrorListResponseModel: model => (StatusCodes.Status422UnprocessableEntity,
                    $"The billing provider rejected the subscription: {string.Join("; ", model.Errors)}"),
                otherwise: raw => MapProviderRejectionTuple(raw.StatusCode, "subscription creation"));
            _logger.LogWarning("Maxio rejected subscription creation for {Reference}: {Message}",
                subscriptionReference, message);
            throw new MaxioProviderException(status, message, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int?)ex.StatusCode >= 400)
            {
                await ReleaseSubscriptionClaimAsync(subscriptionReference, ct);
                throw MapProviderRejection(ex.StatusCode, "subscription creation", ex);
            }

            return await SettleSubscriptionAsync(subscriptionReference, ct, ex);
        }
        catch (SdkConnectionException ex)
        {
            // Covers SdkTimeoutException (its leaf): the write may still have landed.
            return await SettleSubscriptionAsync(subscriptionReference, ct, ex);
        }
    }

    /// <summary>
    /// UNKNOWN OUTCOMES settlement for CreateSubscription, inside the failing write's own catch:
    /// re-read with FindSubscription by the deterministic reference. Found → record and return
    /// it. Absent → the write did not land: release the claim and report the failure. Re-read
    /// itself failed → the claim stays claimed and the outcome is reported as unknown.
    /// </summary>
    private async Task<SubscriptionResult> SettleSubscriptionAsync(
        string subscriptionReference, CancellationToken ct, Exception? cause)
    {
        _logger.LogWarning(cause,
            "Subscription creation outcome unknown for {Reference}; settling by re-read.", subscriptionReference);
        try
        {
            var found = await TryFindSubscriptionAsync(subscriptionReference, ct);
            if (found is not null)
            {
                await RecordSubscriptionResultAsync(subscriptionReference, found, ct);
                _logger.LogInformation(
                    "Settled unknown subscription creation for {Reference}: found subscription {SubscriptionId}.",
                    subscriptionReference, found.Id);
                return new SubscriptionResult(MapSubscription(found), AlreadyExisted: true);
            }
        }
        catch (MaxioProviderException settleEx)
        {
            _logger.LogError(settleEx,
                "The settlement re-read failed for {Reference}; the claim remains until the outcome is known.",
                subscriptionReference);
            throw new MaxioProviderException(StatusCodes.Status503ServiceUnavailable,
                "The Maxio billing provider could not be reached and the subscription outcome could not be confirmed. Please retry shortly.",
                cause);
        }

        await ReleaseSubscriptionClaimAsync(subscriptionReference, ct);
        throw new MaxioProviderException(StatusCodes.Status503ServiceUnavailable,
            "The Maxio billing provider could not confirm the subscription. Please retry shortly.", cause);
    }

    private async Task<Subscription?> TryFindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);

            if (response.Subscription is null)
            {
                _logger.LogWarning(
                    "Maxio answered the subscription lookup for {Reference} with no subscription payload.", reference);
            }

            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.Error.TryGetNoContent(out _))
            {
                // 404 — no subscription with this reference. Any hit elsewhere is treated as
                // "a subscription with this reference exists" and its actual state is surfaced.
                return null;
            }

            _logger.LogWarning(ex, "Maxio subscription lookup by reference {Reference} failed (HTTP {Status}).",
                reference, (int)ex.StatusCode);
            throw MapProviderRejection(ex.StatusCode, "subscription lookup", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response for subscription lookup {Reference}.", reference);
            throw new MaxioProviderException(StatusCodes.Status502BadGateway,
                "The Maxio billing provider returned a response that could not be processed.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Could not reach Maxio for subscription lookup {Reference}.", reference);
            throw new MaxioProviderException(StatusCodes.Status502BadGateway,
                "Could not reach the Maxio billing provider.", ex);
        }
    }

    // ───────────────────────────────────────────── Claims (the app's own store)

    private async Task<bool> TryClaimCustomerAsync(string customerReference, CancellationToken ct)
    {
        // Detach any already-tracked instance with this claim key first: a same-scope prior
        // claim would otherwise surface as an EF identity-map conflict instead of the store's
        // primary-key refusal, which is the rejection this flow is built on.
        DetachTrackedClaims<MaxioCustomerClaim>(customerReference, c => c.ClaimKey);

        var claim = new MaxioCustomerClaim { ClaimKey = customerReference, CreatedAtUtc = DateTimeOffset.UtcNow };
        _db.MaxioCustomerClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (IsPrimaryKeyRejection(ex))
        {
            // The store refused the second claim — this is the rejection, caught here.
            // Relational providers raise DbUpdateException; the InMemory provider raises an
            // ArgumentException from its store dictionary for the same primary-key conflict.
            Detach(claim);
            _logger.LogDebug(ex, "Customer claim {ClaimKey} already exists.", customerReference);
            return false;
        }
    }

    private async Task RecordCustomerResultAsync(string customerReference, int? maxioCustomerId, CancellationToken ct)
    {
        var claim = _db.MaxioCustomerClaims.Find(customerReference);
        if (claim is null)
        {
            return;
        }

        claim.MaxioCustomerId = maxioCustomerId;
        await SaveClaimChangesAsync(ct, "customer");
    }

    private async Task ReleaseCustomerClaimAsync(string customerReference, CancellationToken ct)
    {
        var claim = _db.MaxioCustomerClaims.Find(customerReference);
        if (claim is null)
        {
            return;
        }

        _db.MaxioCustomerClaims.Remove(claim);
        await SaveClaimChangesAsync(ct, "customer");
    }

    private async Task<bool> TryClaimSubscriptionAsync(string subscriptionReference, CancellationToken ct)
    {
        DetachTrackedClaims<MaxioSubscriptionClaim>(subscriptionReference, c => c.ClaimKey);

        var claim = new MaxioSubscriptionClaim { ClaimKey = subscriptionReference, CreatedAtUtc = DateTimeOffset.UtcNow };
        _db.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (IsPrimaryKeyRejection(ex))
        {
            // See TryClaimCustomerAsync for the two provider shapes of the PK refusal.
            Detach(claim);
            _logger.LogDebug(ex, "Subscription claim {ClaimKey} already exists.", subscriptionReference);
            return false;
        }
    }

    private async Task RecordSubscriptionResultAsync(string subscriptionReference, Subscription subscription, CancellationToken ct)
    {
        var claim = _db.MaxioSubscriptionClaims.Find(subscriptionReference);
        if (claim is null)
        {
            return;
        }

        claim.MaxioSubscriptionId = subscription.Id;
        claim.SubscriptionState = subscription.State?.Value;
        await SaveClaimChangesAsync(ct, "subscription");
    }

    private async Task ReleaseSubscriptionClaimAsync(string subscriptionReference, CancellationToken ct)
    {
        var claim = _db.MaxioSubscriptionClaims.Find(subscriptionReference);
        if (claim is null)
        {
            return;
        }

        _db.MaxioSubscriptionClaims.Remove(claim);
        await SaveClaimChangesAsync(ct, "subscription");
    }

    private async Task SaveClaimChangesAsync(CancellationToken ct, string kind)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            // The provider write already settled; a claim-bookkeeping failure must not turn a
            // successful operation into a reported failure.
            _logger.LogWarning(ex, "Failed to update the {Kind} claim row.", kind);
        }
    }

    private void Detach(MaxioCustomerClaim claim) => _db.Entry(claim).State = EntityState.Detached;
    private void Detach(MaxioSubscriptionClaim claim) => _db.Entry(claim).State = EntityState.Detached;

    /// <summary>
    /// The store's primary-key refusal, in the shape each provider raises it:
    /// relational providers wrap it in <see cref="DbUpdateException"/>; the EF InMemory
    /// provider throws a bare <see cref="ArgumentException"/> from its store dictionary.
    /// </summary>
    private static bool IsPrimaryKeyRejection(Exception ex) =>
        ex is DbUpdateException
        || (ex is ArgumentException argumentEx &&
            argumentEx.Message.Contains("same key", StringComparison.OrdinalIgnoreCase));

    private void DetachTrackedClaims<T>(string claimKey, Func<T, string> keySelector) where T : class
    {
        foreach (var entry in _db.ChangeTracker.Entries<T>()
                     .Where(e => keySelector(e.Entity) == claimKey)
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    // ───────────────────────────────────────────── Identity, references, budget

    /// <summary>
    /// The JWT this API issues carries ClaimTypes.Name (the username) and roles only — there is
    /// no user-id claim. The username is the caller's identity for the billing integration.
    /// </summary>
    private string RequireCallerUsername()
    {
        var principal = _httpContextAccessor.HttpContext?.User;
        var username = principal?.FindFirst(ClaimTypes.Name)?.Value ?? principal?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new MaxioProviderException(StatusCodes.Status401Unauthorized,
                "The access token does not carry a user identity.");
        }

        return username;
    }

    internal static string DeriveCustomerReference(string username) =>
        WithLengthCap("eshop-" + SanitizeForReference(username));

    internal static string DeriveSubscriptionReference(string customerReference, string planHandle) =>
        WithLengthCap(customerReference + "-" + SanitizeForReference(planHandle));

    private static string SanitizeForReference(string value)
    {
        var builder = new StringBuilder(value.Length);
        var pendingDash = false;
        foreach (var c in value.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(c);
                pendingDash = false;
            }
            else if (!pendingDash && builder.Length > 0)
            {
                builder.Append('-');
                pendingDash = true;
            }
        }

        return builder.ToString().Trim('-');
    }

    private static string WithLengthCap(string reference)
    {
        const int maxLength = 80;
        if (reference.Length <= maxLength)
        {
            return reference;
        }

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(reference)))[..8].ToLowerInvariant();
        return string.Concat(reference.AsSpan(0, maxLength - 9), "-", hash);
    }

    private CancellationTokenSource CreateOperationBudget(CancellationToken cancellationToken)
    {
        var requestAborted = _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, requestAborted);
        cts.CancelAfter(OperationBudget);
        return cts;
    }

    // ───────────────────────────────────────────── Error mapping & DTO mapping

    private static MaxioProviderException MapProviderRejection(HttpStatusCode providerStatus, string operation, Exception inner)
    {
        var (status, message) = MapProviderRejectionTuple(providerStatus, operation);
        return new MaxioProviderException(status, message, inner);
    }

    /// <summary>
    /// One mapping from provider failure to caller-facing status, applied at every call site:
    /// our credentials or quota are 5xx (the caller did nothing wrong and cannot fix it);
    /// the provider rejecting the caller's own request keeps its 4xx; anything unmapped is 5xx.
    /// </summary>
    private static (int Status, string Message) MapProviderRejectionTuple(HttpStatusCode providerStatus, string operation)
    {
        var status = (int)providerStatus;
        return status switch
        {
            401 or 403 => (StatusCodes.Status502BadGateway,
                $"The Maxio billing provider rejected our credentials during {operation}."),
            429 => (StatusCodes.Status503ServiceUnavailable,
                $"The Maxio billing provider is rate-limiting requests during {operation}."),
            >= 400 and < 500 => (status,
                $"The Maxio billing provider rejected the request during {operation}."),
            _ => (StatusCodes.Status502BadGateway,
                $"The Maxio billing provider returned an error during {operation}.")
        };
    }

    private static string DescribeCustomerError(CustomerErrorResponseModel model)
    {
        if (model.Errors is null)
        {
            return "the request was rejected.";
        }

        return model.Errors.Match(
            onCustomerError: customerError => customerError.Customer ?? "customer validation failed.",
            onListOfString: list => string.Join("; ", list),
            otherwise: _ => "the request was rejected.");
    }

    private static SubscriptionPlanDto MapPlan(Product product) => new()
    {
        Handle = product.Handle,
        Name = product.Name,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value,
        FormattedPrice = FormatPrice(product.PriceInCents, product.Interval, product.IntervalUnit?.Value),
        InitialChargeInCents = product.InitialChargeInCents,
        TrialPriceInCents = product.TrialPriceInCents,
        RequireCreditCard = product.RequireCreditCard,
        Taxable = product.Taxable,
        ArchivedAt = product.ArchivedAt
    };

    private static SubscriptionDto MapSubscription(Subscription subscription) => new()
    {
        Id = subscription.Id ?? 0,
        Reference = subscription.Reference,
        State = subscription.State?.Value,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents,
        // The generated model declares no next_billing_at; current_period_ends_at is the
        // documented "when the next regularly scheduled attempted charge will occur" field.
        NextBillingAt = subscription.CurrentPeriodEndsAt,
        CreatedAt = subscription.CreatedAt,
        CanceledAt = subscription.CanceledAt
    };

    private static string? FormatPrice(long? priceInCents, int? interval, string? intervalUnit)
    {
        if (priceInCents is null)
        {
            return null;
        }

        var amount = (priceInCents.Value / 100m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        var unit = intervalUnit switch
        {
            "month" => interval is > 1 ? $"every {interval} months" : "per month",
            "day" => interval is > 1 ? $"every {interval} days" : "per day",
            _ => "per billing period"
        };
        return $"${amount} {unit}";
    }

    private static string DescribeAvailablePlans(IReadOnlyList<Product> products)
    {
        var handles = products.Where(p => p.Handle is not null).Select(p => p.Handle);
        return handles.Any() ? string.Join(", ", handles) : "(none — the configured product family offers no plans)";
    }
}