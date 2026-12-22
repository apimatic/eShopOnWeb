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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

/// <summary>
/// Subscription billing against Maxio Advanced Billing, the system of record. Additive to the
/// one-time Catalog → Basket → Order flow; no Maxio SDK type crosses the
/// <see cref="IMaxioSubscriptionService"/> boundary.
/// </summary>
/// <remarks>
/// Write-safety posture (see maxio-advanced-billing-plan.md, §5):
/// <list type="bullet">
/// <item>Neither <c>CreateCustomer</c> nor <c>CreateSubscription</c> carries a provider idempotency
/// key, and the SDK does not resend POSTs on connection failures — so duplicates are prevented by
/// primary-key claims in <see cref="CatalogContext"/> (claim → SDK call → record the result),
/// released when the provider refuses the call.</item>
/// <item>A connection failure on a write leaves the outcome unknown; it is settled in the failing
/// write's own catch by re-reading with the deterministic reference known before the call
/// (customer <c>reference</c> = username; subscription <c>reference</c> = the claim GUID).</item>
/// <item>Every operation goes through one whole-call budget token; <c>options.Timeout</c> bounds a
/// single attempt inside the SDK, not the sum of the calls an endpoint makes.</item>
/// </list>
/// </remarks>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    /// <summary>Products per page request — the request record's maximum (over-200 is clamped by the SDK).</summary>
    private const int PlansPerPage = 200;

    /// <summary>Backstop for the plan page loop: the response carries no total count, so a
    /// short page ends the list; this cap keeps a misbehaving provider from looping forever.
    /// Hitting it refuses the (truncated) answer rather than returning a partial one.</summary>
    private const int MaxPlanPages = 100;

    /// <summary>Whole-call budget for one endpoint operation, enforced here (one home), linked
    /// with the caller's token so a disconnected client stops the outbound work too.</summary>
    private static readonly TimeSpan TotalCallBudget = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Subscription states in which an existing subscription to the same plan counts as live and
    /// blocks a duplicate enrollment: transient (pending, assessing), live (trialing, active,
    /// paused) and problem (soft_failure, past_due, unpaid) states, plus awaiting_signup.
    /// End-of-life states (canceled, expired, failed_to_create, on_hold, suspended, trial_ended)
    /// do not block — a user may enroll again after one.
    /// </summary>
    private static readonly SubscriptionState[] BlockingSubscriptionStates =
    {
        SubscriptionState.Pending,
        SubscriptionState.Trialing,
        SubscriptionState.Assessing,
        SubscriptionState.Active,
        SubscriptionState.SoftFailure,
        SubscriptionState.PastDue,
        SubscriptionState.Paused,
        SubscriptionState.Unpaid,
        SubscriptionState.AwaitingSignup
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IAppLogger<MaxioSubscriptionService> _logger;
    private readonly MaxioSettings _settings;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        UserManager<ApplicationUser> userManager,
        IAppLogger<MaxioSubscriptionService> logger,
        IOptions<MaxioSettings> settings)
    {
        _client = client;
        _db = db;
        _userManager = userManager;
        _logger = logger;
        _settings = settings.Value;

        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "'Maxio:ProductFamilyHandle' is not configured. Set it via user-secrets, environment variables or your secret store before starting the app.");
        }
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        using var budget = NewBudgetTokenSource(cancellationToken);
        return await ListPlansInternalAsync(budget.Token);
    }

    public async Task<SubscriptionResult> SubscribeAsync(string username, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new MaxioSubscriptionException("A user identity is required to subscribe.");
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioSubscriptionException("A plan handle is required.");
        }

        using var budget = NewBudgetTokenSource(cancellationToken);
        var ct = budget.Token;

        // 1. Cross-operation invariant: the plan must be one this application offers — a product
        //    of the configured family. The list is read on every subscribe (numeric ids are not
        //    stable; handles are). Checked before any provider write.
        var plans = await ListPlansInternalAsync(ct);
        if (!plans.Any(plan => plan.Handle == planHandle))
        {
            throw new MaxioSubscriptionException(
                $"Plan '{planHandle}' is not one of the plans offered by product family '{_settings.ProductFamilyHandle}'.",
                400);
        }

        // 2. Ensure the Maxio customer exists (idempotent: provider-state check, then a
        //    primary-key claim, then create).
        var customerId = await EnsureCustomerAsync(username, ct);

        // 3. State guard: an existing live subscription to the same plan is returned as-is —
        //    a repeat subscribe never creates a duplicate at the provider.
        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, ct);
        var existingLive = subscriptions
            .Select(response => response.Subscription)
            .FirstOrDefault(subscription => subscription is not null
                && subscription.Product?.Handle == planHandle
                && IsBlockingState(subscription.State));
        if (existingLive is not null)
        {
            _logger.LogInformation("The caller already has a live subscription to plan '{PlanHandle}'; returning it.", planHandle);
            return new SubscriptionResult { Subscription = ToUserSubscriptionDto(existingLive), Created = false };
        }

        // 4./5./6. Claim → create → record.
        return await ClaimAndCreateSubscriptionAsync(username, planHandle, customerId, ct);
    }

    public async Task<IReadOnlyList<UserSubscriptionDto>> ListMySubscriptionsAsync(string username, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new MaxioSubscriptionException("A user identity is required to list subscriptions.");
        }

        using var budget = NewBudgetTokenSource(cancellationToken);
        var ct = budget.Token;

        // A user with no Maxio customer yet has no subscriptions — an empty list, not an error.
        var customer = await TryReadCustomerByReferenceAsync(username, ct);
        if (customer?.Id is not int customerId)
        {
            return Array.Empty<UserSubscriptionDto>();
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, ct);
        var result = new List<UserSubscriptionDto>();
        foreach (var response in subscriptions)
        {
            if (response.Subscription is { } subscription)
            {
                result.Add(ToUserSubscriptionDto(subscription));
            }
        }

        return result;
    }

    // ------------------------------------------------------------------
    // Plans
    // ------------------------------------------------------------------

    private async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansInternalAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlanDto>();

        // The SDK fetches only the page requested; the response carries no total count, so a
        // page shorter than PerPage (or empty) is the end. Bounded by MaxPlanPages regardless.
        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlansPerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw MapListProductsError(ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Translate(ex, "ListProductsForProductFamily");
            }

            foreach (var productResponse in response)
            {
                if (productResponse.Product is { } product)
                {
                    plans.Add(ToPlanDto(product));
                }
            }

            if (response.Count < PlansPerPage)
            {
                break;
            }

            if (page >= MaxPlanPages)
            {
                // A truncated list that looks complete is a wrong answer — refuse instead.
                throw new MaxioSubscriptionException(
                    $"The configured product family returned more than {MaxPlanPages * PlansPerPage} products; refusing to return a truncated plan list.",
                    502);
            }
        }

        return plans;
    }

    private static SubscriptionPlanDto ToPlanDto(Product product) => new()
    {
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value,
        Taxable = product.Taxable
    };

    // ------------------------------------------------------------------
    // Customer ensure
    // ------------------------------------------------------------------

    /// <summary>
    /// Ensures a Maxio customer exists for <paramref name="username"/>, using the username as the
    /// customer reference (the provider enforces reference uniqueness). Returns the customer id.
    /// </summary>
    private async Task<int> EnsureCustomerAsync(string username, CancellationToken ct)
    {
        // Provider-state check first. This is a state check, not a refusal — it lets two callers
        // through; the claim insert below is what refuses the second one. It also survives the
        // loss of claim rows (the in-memory store does not outlive the process).
        var existing = await TryReadCustomerByReferenceAsync(username, ct);
        if (existing?.Id is int existingId)
        {
            await RecordCustomerIdIfClaimedAsync(username, existingId, ct);
            return existingId;
        }

        // Claim — refuses a second concurrent caller before any provider write.
        var claim = new MaxioCustomerClaim
        {
            ExternalUserId = username,
            ClaimedUtc = DateTimeOffset.UtcNow
        };

        if (!await TryAddClaimAsync(_db.MaxioCustomerClaims, claim, ct))
        {
            // Another caller holds the claim. It may already have completed — reconcile by
            // reading provider state before reporting in-progress.
            var found = await TryReadCustomerByReferenceAsync(username, ct);
            if (found?.Id is int foundId)
            {
                await RecordCustomerIdIfClaimedAsync(username, foundId, ct);
                return foundId;
            }

            throw new MaxioSubscriptionException(
                "Customer creation is already in progress for this account; try again shortly.",
                409);
        }

        var (firstName, lastName) = DeriveNameParts(username);
        var email = await ResolveEmailAsync(username);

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
                            Reference = username
                        }
                    }
                },
                cancellationToken: ct);

            if (response.Customer.Id is not int customerId)
            {
                throw new MaxioSubscriptionException(
                    "Maxio accepted the customer but returned no customer id.", 502);
            }

            claim.MaxioCustomerId = customerId;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Maxio customer created (claim acquired).");
            return customerId;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            // The provider refused the call — release the claim and surface the rejection.
            await ReleaseClaimAsync(claim, ct);
            throw MapCreateCustomerError(ex);
        }
        catch (SdkTimeoutException ex)
        {
            return await SettleUnknownCustomerAsync(claim, ct, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleUnknownCustomerAsync(claim, ct, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // An unreadable 2xx body means the create may have landed — settle it.
            return await SettleUnknownCustomerAsync(claim, ct, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nothing usable was sent or received (credential/config faults, unexpected errors):
            // the provider did not act — release the claim.
            await ReleaseClaimAsync(claim, ct);
            throw Translate(ex, "CreateCustomer");
        }
    }

    /// <summary>
    /// Settles a CreateCustomer write whose connection failed after the provider may have acted:
    /// re-read by the deterministic reference (the username) known before the call.
    /// </summary>
    private async Task<int> SettleUnknownCustomerAsync(MaxioCustomerClaim claim, CancellationToken ct, Exception original)
    {
        Customer? found;
        try
        {
            found = await TryReadCustomerByReferenceAsync(claim.ExternalUserId, ct);
        }
        catch (Exception reReadEx) when (reReadEx is not OperationCanceledException)
        {
            // The re-read failed too: the outcome is still unknown. Keep the claim (it blocks
            // duplicates) and report the original failure.
            throw Translate(original, "CreateCustomer");
        }

        if (found?.Id is int foundId)
        {
            claim.MaxioCustomerId = foundId;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Maxio customer was created despite a connection failure; settled by reference re-read.");
            return foundId;
        }

        // Clean miss: the provider did not act — release the claim and report the failure.
        await ReleaseClaimAsync(claim, CancellationToken.None);
        throw Translate(original, "CreateCustomer");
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
        catch (ApiException<RawError> ex) when (ex.Error.StatusCode == HttpStatusCode.NotFound)
        {
            // UNVERIFIED: which status a missing reference returns is not documented. 404 is the
            // typed-404 precedent in this SDK (UpdateCustomer/FindSubscription) — treat it as a
            // miss; any other error status is a failure and is translated below.
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, "ReadCustomerByReference");
        }
    }

    private async Task RecordCustomerIdIfClaimedAsync(string username, int customerId, CancellationToken ct)
    {
        var claim = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(c => c.ExternalUserId == username, ct);
        if (claim is not null && claim.MaxioCustomerId != customerId)
        {
            claim.MaxioCustomerId = customerId;
            await _db.SaveChangesAsync(ct);
        }
    }

    private async Task ReleaseClaimAsync(MaxioCustomerClaim claim, CancellationToken ct)
    {
        try
        {
            _db.MaxioCustomerClaims.Remove(claim);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Could not release the customer claim: {Message}", ex.Message);
        }
    }

    // ------------------------------------------------------------------
    // Subscription claim + create
    // ------------------------------------------------------------------

    private async Task<SubscriptionResult> ClaimAndCreateSubscriptionAsync(string username, string planHandle, int customerId, CancellationToken ct)
    {
        // Two attempts: a claim whose first request completed but whose subscription is no longer
        // live is stale — release it and retry once. A claim whose first request is still running
        // is never stolen.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioSubscriptionClaim
            {
                ExternalUserId = username,
                ProductHandle = planHandle,
                Reference = Guid.NewGuid().ToString(),
                ClaimedUtc = DateTimeOffset.UtcNow
            };

            if (!await TryAddClaimAsync(_db.MaxioSubscriptionClaims, claim, ct))
            {
                var stored = await _db.MaxioSubscriptionClaims.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.ExternalUserId == username && c.ProductHandle == planHandle, ct);

                if (stored?.MaxioSubscriptionId is int storedSubscriptionId)
                {
                    // The first request completed. If its subscription is still live, return it.
                    var previous = await TryFindSubscriptionByReferenceAsync(stored.Reference, ct);
                    if (previous is not null && IsBlockingState(previous.State))
                    {
                        return new SubscriptionResult { Subscription = ToUserSubscriptionDto(previous), Created = false };
                    }

                    // Stale claim (the subscription was canceled/expired or is gone): release it
                    // and retry the claim once — the user is legitimately re-enrolling.
                    var stale = await _db.MaxioSubscriptionClaims
                        .FirstOrDefaultAsync(c => c.ExternalUserId == username && c.ProductHandle == planHandle, ct);
                    if (stale is not null)
                    {
                        _db.MaxioSubscriptionClaims.Remove(stale);
                        await _db.SaveChangesAsync(ct);
                    }

                    continue;
                }

                // The first request is in progress (or died without settling) — 409, no second
                // SDK call.
                throw new MaxioSubscriptionException(
                    "A subscription request for this plan is already in progress; try again shortly.",
                    409);
            }

            return await CreateSubscriptionWithSettlementAsync(claim, customerId, ct);
        }

        throw new MaxioSubscriptionException(
            "The subscription claim could not be acquired; try again shortly.", 409);
    }

    private async Task<SubscriptionResult> CreateSubscriptionWithSettlementAsync(MaxioSubscriptionClaim claim, int customerId, CancellationToken ct)
    {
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
                            // The request record marks nothing required; these are the members the
                            // endpoint's own docs tie to acceptance: a customer and a product
                            // (by handle), plus the app-supplied reference used to reconcile an
                            // unknown outcome.
                            CustomerId = customerId,
                            ProductHandle = claim.ProductHandle,
                            Reference = claim.Reference
                        }
                    }
                },
                cancellationToken: ct);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            // The provider refused the call — release the claim and surface the rejection.
            await ReleaseClaimAsync(claim, ct);
            throw MapCreateSubscriptionError(ex);
        }
        catch (SdkTimeoutException ex)
        {
            return await SettleUnknownSubscriptionAsync(claim, ct, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleUnknownSubscriptionAsync(claim, ct, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            return await SettleUnknownSubscriptionAsync(claim, ct, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await ReleaseClaimAsync(claim, ct);
            throw Translate(ex, "CreateSubscription");
        }

        if (response.Subscription is not { } created)
        {
            // The create was accepted but the subscription did not come back — settle by
            // reference rather than reporting a blind failure.
            return await SettleUnknownSubscriptionAsync(claim, ct,
                new MaxioSubscriptionException("Maxio accepted the subscription but returned no subscription.", 502));
        }

        claim.MaxioSubscriptionId = created.Id;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Subscription created (claim reference {Reference}).", claim.Reference);
        return new SubscriptionResult { Subscription = ToUserSubscriptionDto(created), Created = true };
    }

    /// <summary>
    /// Settles a CreateSubscription write whose connection failed after the provider may have
    /// acted: re-read by the claim reference GUID generated and stored before the call.
    /// </summary>
    private async Task<SubscriptionResult> SettleUnknownSubscriptionAsync(MaxioSubscriptionClaim claim, CancellationToken ct, Exception original)
    {
        Subscription? found;
        try
        {
            found = await TryFindSubscriptionByReferenceAsync(claim.Reference, ct);
        }
        catch (Exception reReadEx) when (reReadEx is not OperationCanceledException)
        {
            // The re-read failed too: the outcome is still unknown. Keep the claim (it blocks
            // duplicates) and report the original failure.
            throw Translate(original, "CreateSubscription");
        }

        if (found is not null)
        {
            claim.MaxioSubscriptionId = found.Id;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Subscription was created despite a connection failure; settled by reference re-read.");
            return new SubscriptionResult { Subscription = ToUserSubscriptionDto(found), Created = true };
        }

        // Clean miss: the provider did not act — release the claim and report the failure.
        await ReleaseClaimAsync(claim, CancellationToken.None);
        throw Translate(original, "CreateSubscription");
    }

    private async Task<Subscription?> TryFindSubscriptionByReferenceAsync(string reference, CancellationToken ct)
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
            // 404 — no subscription with this reference.
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, "FindSubscription");
        }
    }

    private async Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        try
        {
            return await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, "ListCustomerSubscriptions");
        }
    }

    private async Task ReleaseClaimAsync(MaxioSubscriptionClaim claim, CancellationToken ct)
    {
        try
        {
            _db.MaxioSubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Could not release the subscription claim {Reference}: {Message}", claim.Reference, ex.Message);
        }
    }

    /// <summary>
    /// Inserts a claim row, returning false when the claim is already held. The refusal shape
    /// differs by provider: SQL Server-family providers raise <see cref="DbUpdateException"/>;
    /// the in-memory provider raises a raw <see cref="ArgumentException"/> from its dictionary
    /// storage (plan §5 row 9 — primary keys are refused by every provider, in one of these
    /// two shapes). The failed entry is detached either way, so later queries or inserts on
    /// the same key do not hit a change-tracker identity conflict.
    /// </summary>
    private async Task<bool> TryAddClaimAsync<TEntity>(DbSet<TEntity> set, TEntity claim, CancellationToken ct)
        where TEntity : class
    {
        set.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch (ArgumentException ex) when (ex.Message.Contains("same key has already been added", StringComparison.Ordinal))
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private static bool IsBlockingState(SubscriptionState? state) =>
        state is not null && Array.Exists(BlockingSubscriptionStates, blocking => blocking == state);

    private static UserSubscriptionDto ToUserSubscriptionDto(Subscription subscription) => new()
    {
        SubscriptionId = subscription.Id,
        Reference = subscription.Reference,
        ProductHandle = subscription.Product?.Handle,
        ProductName = subscription.Product?.Name,
        ProductPriceInCents = subscription.ProductPriceInCents,
        State = subscription.State?.Value,
        // The billing system carries no next_billing_at field; current_period_ends_at is
        // documented as when the next regularly scheduled attempted charge will occur.
        NextBillingDate = subscription.CurrentPeriodEndsAt,
        ActivatedAt = subscription.ActivatedAt,
        CanceledAt = subscription.CanceledAt,
        ExpiresAt = subscription.ExpiresAt,
        Currency = subscription.Currency
    };

    // ------------------------------------------------------------------
    // Identity helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Maxio requires a first/last name. The eShopOnWeb account carries no name properties, so
    /// they are derived from the username local-part (split on '.' / '_'; a single token is
    /// repeated). UNVERIFIED against the provider — its 422 payload names the rejected field.
    /// </summary>
    private static (string FirstName, string LastName) DeriveNameParts(string username)
    {
        var localPart = username.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_' }, StringSplitOptions.RemoveEmptyEntries);
        var first = Capitalize(parts.Length > 0 ? parts[0] : localPart);
        var last = Capitalize(parts.Length > 1 ? parts[1] : first);
        return (first, last);
    }

    private static string Capitalize(string value) =>
        string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value[1..];

    private async Task<string> ResolveEmailAsync(string username)
    {
        var user = await _userManager.FindByNameAsync(username);
        if (!string.IsNullOrWhiteSpace(user?.Email))
        {
            return user.Email!;
        }

        if (username.Contains('@'))
        {
            return username;
        }

        throw new MaxioSubscriptionException(
            "The account behind this token has no email on record; Maxio requires one to create the customer.",
            400);
    }

    // ------------------------------------------------------------------
    // Error boundary
    // ------------------------------------------------------------------

    /// <summary>
    /// One ladder for every SDK failure, applied at every call site: leaves first,
    /// <see cref="SdkException"/> last. Provider 4xx keeps its status (the caller can act on it);
    /// transport/credential faults become 5xx. The message is caller-safe.
    /// </summary>
    private static MaxioSubscriptionException Translate(Exception ex, string operation) => ex switch
    {
        ResponseDeserializationException rde => new MaxioSubscriptionException(
            $"Maxio returned a response that could not be processed ({operation}).",
            (int?)rde.StatusCode ?? 502,
            rde),
        SdkTimeoutException ste => new MaxioSubscriptionException(
            $"Maxio did not respond within {ste.Timeout} ({operation}).",
            504,
            ste),
        SdkConnectionException sce => new MaxioSubscriptionException(
            $"Could not reach Maxio ({operation}).",
            502,
            sce),
        AuthSchemeException ase => new MaxioSubscriptionException(
            $"Maxio credentials are missing or were rejected ({operation}).",
            502,
            ase),
        ApiException apiEx => new MaxioSubscriptionException(
            $"Maxio returned HTTP {(int)apiEx.StatusCode} ({operation}).",
            (int)apiEx.StatusCode,
            apiEx),
        SdkException sdkEx => new MaxioSubscriptionException(
            $"The Maxio call failed ({operation}).",
            502,
            sdkEx),
        _ => new MaxioSubscriptionException(
            $"Unexpected error while calling Maxio ({operation}).",
            500,
            ex)
    };

    private static MaxioSubscriptionException MapListProductsError(ApiException<ListProductsForProductFamilyError> ex)
    {
        var detail = ex.Error.Match(
            onString: value => $"The configured product family could not be read: {value}",
            otherwise: raw => $"HTTP {(int)ex.StatusCode}: {raw.ReadAsString()}");
        return new MaxioSubscriptionException(detail, (int)ex.StatusCode, ex);
    }

    private static MaxioSubscriptionException MapCreateCustomerError(ApiException<CreateCustomerError> ex)
    {
        var detail = ex.Error.Match(
            onCustomerErrorResponseModel: model => DescribeCustomerErrors(model),
            otherwise: raw => $"HTTP {(int)ex.StatusCode}: {raw.ReadAsString()}");
        return new MaxioSubscriptionException($"Maxio rejected the customer creation: {detail}", (int)ex.StatusCode, ex);
    }

    private static string DescribeCustomerErrors(CustomerErrorResponseModel model)
    {
        var errors = model.Errors;
        if (errors is null)
        {
            return "the customer was rejected";
        }

        if (errors.TryGetCustomerError(out var customerError))
        {
            return customerError?.Customer ?? "the customer was rejected";
        }

        if (errors.TryGetListOfString(out var strings))
        {
            return string.Join("; ", strings ?? Array.Empty<string>());
        }

        return "the customer was rejected";
    }

    private static MaxioSubscriptionException MapCreateSubscriptionError(ApiException<CreateSubscriptionError> ex)
    {
        var detail = ex.Error.Match(
            onErrorListResponseModel: model => model.Errors is { Count: > 0 }
                ? string.Join("; ", model.Errors)
                : "the subscription was rejected",
            otherwise: raw => $"HTTP {(int)ex.StatusCode}: {raw.ReadAsString()}");
        return new MaxioSubscriptionException($"Maxio rejected the subscription: {detail}", (int)ex.StatusCode, ex);
    }

    private static CancellationTokenSource NewBudgetTokenSource(CancellationToken external)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(external);
        cts.CancelAfter(TotalCallBudget);
        return cts;
    }
}