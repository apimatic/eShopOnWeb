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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The only place that talks to Maxio. Maxio is the billing system of record; the local store only holds
/// short-lived "claims" that stop a double-submit from reaching Maxio twice.
/// </summary>
public class MaxioSubscriptionService
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, MaxioSettings settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>One total deadline for a whole endpoint call, linked to the caller's own cancellation.</summary>
    public CancellationTokenSource CreateBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.TotalTimeoutSeconds));
        return cts;
    }

    // ---------------------------------------------------------------- plans

    public async Task<(List<SubscriptionPlanDto> Plans, bool IsComplete)> ListPlansAsync(CancellationToken ct)
    {
        var (products, complete) = await ListOfferedProductsAsync(ct);
        var plans = products.Select(p => new SubscriptionPlanDto
        {
            Handle = p.Handle ?? string.Empty,
            Name = p.Name ?? p.Handle ?? string.Empty,
            Description = p.Description,
            PriceInCents = p.PriceInCents ?? 0,
            Interval = p.Interval,
            IntervalUnit = p.IntervalUnit?.Value
        }).ToList();
        return (plans, complete);
    }

    /// <summary>The set of plans this application offers: non-archived products of the configured family.</summary>
    private async Task<(List<Product> Products, bool IsComplete)> ListOfferedProductsAsync(CancellationToken ct)
    {
        var result = new List<Product>();
        var familyId = "handle:" + _settings.ProductFamilyHandle;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = familyId, Page = page, PerPage = PlansPerPage },
                    cancellationToken: ct);
            }
            catch (Exception ex) when (ex is SdkException)
            {
                throw Translate(ex, "list plans");
            }

            result.AddRange(items.Select(i => i.Product).Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle)));
            if (items.Count < PlansPerPage)
                return (result, true);
        }
        _logger.LogWarning("Maxio plan listing stopped at the {Pages}-page guard", MaxPlanPages);
        return (result, false);
    }

    // ---------------------------------------------------------------- identity

    public static string ReferenceFor(string userName) => userName.Trim();

    private async Task<string> EmailForAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        return string.IsNullOrWhiteSpace(email) ? userName : email;
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new MaxioBillingException(400, "planHandle is required.");

        // Invariant: the plan must be one the configured family offers (not just something that exists in Maxio).
        var (offered, complete) = await ListOfferedProductsAsync(ct);
        var plan = offered.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (!complete)
                throw new MaxioBillingException(503, "The plan list could not be fully loaded; try again later.");
            throw new MaxioBillingException(400, $"'{planHandle}' is not an available subscription plan.");
        }

        var reference = ReferenceFor(userName);
        var customerId = await EnsureCustomerAsync(reference, userName, ct);
        var claimKey = $"{reference}|{plan.Handle}";

        var claim = await ClaimSubscriptionAsync(claimKey, plan.Handle!, customerId);

        Subscription created;
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        Reference = claimKey,
                        PaymentCollectionMethod = _settings.CollectionMethodOrNull()
                    }
                }
            }, cancellationToken: ct);
            created = response.Subscription ?? throw new MaxioBillingException(502, "Billing returned an empty subscription.");
        }
        catch (ApiException<CreateSubscriptionError> ex) when ((int)ex.StatusCode < 500)
        {
            await ReleaseSubscriptionClaimAsync(claim);
            var detail = ex.Error.Match(
                onErrorListResponse1: e => string.Join("; ", e.Errors),
                otherwise: raw => $"HTTP {(int)raw.StatusCode}");
            _logger.LogWarning("Maxio refused CreateSubscription with HTTP {Status}", (int)ex.StatusCode);
            throw new MaxioBillingException((int)ex.StatusCode == 422 ? 422 : 502,
                (int)ex.StatusCode == 422 ? $"Billing refused the subscription: {detail}" : "Billing is unavailable.", ex);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            // The write may have landed. Settle it here by re-reading Maxio by the reference we sent.
            _logger.LogError(ex, "CreateSubscription outcome unknown for claim {ClaimKey}", claimKey);
            created = await SettleSubscriptionAsync(claim, customerId, claimKey, ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            await ReleaseSubscriptionClaimAsync(claim);
            throw Translate(ex, "create subscription");
        }

        await CompleteSubscriptionClaimAsync(claim, created.Id);
        _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId}", created.Id, customerId);
        return ToDto(created);
    }

    private async Task<MaxioSubscriptionClaim> ClaimSubscriptionAsync(string claimKey, string planHandle, int customerId)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioSubscriptionClaim { ClaimKey = claimKey, PlanHandle = planHandle, Status = MaxioClaimStatus.Pending };
            _db.MaxioSubscriptionClaims.Add(claim);
            try
            {
                // The claim is its own write, made BEFORE the Maxio call; the store refuses a second claim on the same key.
                await _db.SaveChangesAsync(CancellationToken.None);
                return claim;
            }
            catch (Exception ex) when (IsClaimRefused(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await _db.MaxioSubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == claimKey);
                if (existing?.Status == MaxioClaimStatus.Unknown && attempt == 0)
                {
                    // An earlier attempt ended ambiguously: re-read Maxio before deciding.
                    using var settleCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var found = await FindSubscriptionByReferenceAsync(customerId, claimKey, settleCts.Token);
                    if (found is null)
                    {
                        await ReleaseKeyAsync(claimKey);
                        continue; // nothing at Maxio: claim again
                    }
                    await CompleteKeyAsync(claimKey, found.Id);
                }
                throw new DuplicateException("A subscription to this plan is already active or being created for this user.");
            }
        }
        throw new DuplicateException("A subscription to this plan is already being created for this user.");
    }

    private async Task<Subscription> SettleSubscriptionAsync(MaxioSubscriptionClaim claim, int customerId, string claimKey, Exception cause)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Subscription? found;
        try
        {
            found = await FindSubscriptionByReferenceAsync(customerId, claimKey, cts.Token);
        }
        catch (Exception reread)
        {
            _logger.LogError(reread, "Could not re-read Maxio to settle claim {ClaimKey}; leaving it Unknown", claimKey);
            claim.Status = MaxioClaimStatus.Unknown;
            await SaveQuietlyAsync();
            throw new MaxioBillingException(502, "The subscription outcome is unknown; check my-subscriptions before retrying.", cause);
        }
        if (found is not null)
            return found;

        await ReleaseSubscriptionClaimAsync(claim);
        throw new MaxioBillingException(502, "Billing did not respond; no subscription was created. Please retry.", cause);
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(int customerId, string claimKey, CancellationToken ct)
    {
        IReadOnlyList<SubscriptionResponse> subs;
        try
        {
            subs = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex, "list subscriptions");
        }
        return subs.Select(s => s.Subscription).FirstOrDefault(s => s is not null && s.Reference == claimKey);
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        _db.MaxioSubscriptionClaims.Remove(claim);
        await SaveQuietlyAsync();
    }

    private async Task ReleaseKeyAsync(string claimKey)
    {
        var row = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(c => c.ClaimKey == claimKey);
        if (row is not null) { _db.MaxioSubscriptionClaims.Remove(row); await SaveQuietlyAsync(); }
    }

    private async Task CompleteKeyAsync(string claimKey, int? subscriptionId)
    {
        var row = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(c => c.ClaimKey == claimKey);
        if (row is not null) { row.Status = MaxioClaimStatus.Complete; row.MaxioSubscriptionId = subscriptionId; await SaveQuietlyAsync(); }
    }

    private async Task CompleteSubscriptionClaimAsync(MaxioSubscriptionClaim claim, int? subscriptionId)
    {
        claim.Status = MaxioClaimStatus.Complete;
        claim.MaxioSubscriptionId = subscriptionId;
        await SaveQuietlyAsync();
    }

    /// <summary>Bookkeeping must never turn an already-done Maxio write into an error.</summary>
    private async Task SaveQuietlyAsync()
    {
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to persist a Maxio claim update"); }
    }

    // ---------------------------------------------------------------- customer

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // Maxio has no customer with this reference
        }
        catch (Exception ex) when (ex is SdkException)
        {
            // An unreadable answer is NOT "no customer": it must not trigger a create.
            throw Translate(ex, "look up customer");
        }
    }

    private async Task<int> EnsureCustomerAsync(string reference, string userName, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(reference, ct);
        if (existing is int id) return id;

        var claim = new MaxioCustomerClaim { Reference = reference, Status = MaxioClaimStatus.Pending };
        _db.MaxioCustomerClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (IsClaimRefused(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            // Another request is creating this customer right now: reuse it if it already exists, otherwise refuse.
            if (await FindCustomerIdAsync(reference, ct) is int raced) return raced;
            throw new DuplicateException("This user's billing customer is already being created; retry shortly.");
        }

        var email = await EmailForAsync(userName);
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        try
        {
            var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                        LastName = "Subscriber",
                        Email = email,
                        Reference = reference
                    }
                }
            }, cancellationToken: ct);
            var newId = response.Customer.Id ?? throw new MaxioBillingException(502, "Billing returned a customer without an id.");
            await ReleaseCustomerClaimAsync(claim); // Maxio now holds the durable record (unique reference)
            return newId;
        }
        catch (ApiException<CreateCustomerError> ex) when ((int)ex.StatusCode < 500)
        {
            await ReleaseCustomerClaimAsync(claim);
            _logger.LogWarning("Maxio refused CreateCustomer with HTTP {Status}", (int)ex.StatusCode);
            throw new MaxioBillingException((int)ex.StatusCode == 422 ? 422 : 502,
                (int)ex.StatusCode == 422 ? "Billing refused the customer details." : "Billing is unavailable.", ex);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            _logger.LogError(ex, "CreateCustomer outcome unknown for {Reference}", reference);
            // Settle: re-read by the reference we sent. Maxio enforces unique customer references, so releasing the claim is safe.
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var found = await FindCustomerIdAsync(reference, cts.Token);
                await ReleaseCustomerClaimAsync(claim);
                if (found is int settled) return settled;
            }
            catch (Exception reread)
            {
                await ReleaseCustomerClaimAsync(claim);
                _logger.LogError(reread, "Could not re-read Maxio customer {Reference}", reference);
            }
            throw new MaxioBillingException(502, "Billing did not respond; please retry.", ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            await ReleaseCustomerClaimAsync(claim);
            throw Translate(ex, "create customer");
        }
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerClaim claim)
    {
        _db.MaxioCustomerClaims.Remove(claim);
        await SaveQuietlyAsync();
    }

    // ---------------------------------------------------------------- my subscriptions

    public async Task<List<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(ReferenceFor(userName), ct);
        if (customerId is not int id) return new List<SubscriptionDto>();

        IReadOnlyList<SubscriptionResponse> subs;
        try
        {
            subs = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = id }, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex, "list subscriptions");
        }
        return subs.Select(s => s.Subscription).Where(s => s is not null).Select(s => ToDto(s!)).ToList();
    }

    // ---------------------------------------------------------------- helpers

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt
    };

    /// <summary>What the store raises when it refuses a second claim on the same primary key (relational: DbUpdateException; the in-memory provider: ArgumentException/InvalidOperationException).</summary>
    private static bool IsClaimRefused(Exception ex) => ex is DbUpdateException or InvalidOperationException or ArgumentException;

    /// <summary>A write whose connection failed, timed out, was cancelled, hit a 5xx or returned an unreadable 2xx may have been applied.</summary>
    private static bool IsUnknownOutcome(Exception ex) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ResponseDeserializationException r => (int)r.StatusCode is >= 200 and < 300 || (int)r.StatusCode >= 500,
        ApiException a => (int)a.StatusCode >= 500,
        OperationCanceledException => true,
        _ => false
    };

    /// <summary>One mapping from SDK failure kind to what our caller sees. Our credentials/quota problems are not the caller's fault.</summary>
    private MaxioBillingException Translate(Exception ex, string operation)
    {
        switch (ex)
        {
            case ApiException api:
                _logger.LogWarning("Maxio {Operation} failed with HTTP {Status} ({Kind})", operation, (int)api.StatusCode, api.GetType().Name);
                return new MaxioBillingException(502, "Billing is unavailable.", ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio {Operation} timed out", operation);
                return new MaxioBillingException(504, "Billing did not respond in time.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or were refused ({Operation})", operation);
                return new MaxioBillingException(502, "Billing is unavailable.", ex);
            default:
                _logger.LogError(ex, "Maxio {Operation} could not reach billing", operation);
                return new MaxioBillingException(502, "Billing is unreachable.", ex);
        }
    }
}
