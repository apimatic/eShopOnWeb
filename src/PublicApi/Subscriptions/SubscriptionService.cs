using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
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
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribe flow over Maxio Advanced Billing. Every Maxio write follows: claim (primary-key insert in the app's own DB)
/// -> Maxio call -> record the result. Writes are never auto-retried by the SDK (MaxRetries = 0); an ambiguous
/// outcome is settled by re-reading Maxio by the reference that was sent.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(2);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, CatalogContext db, UserManager<ApplicationUser> users,
        IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanListResult> GetPlansAsync(CancellationToken ct)
    {
        using var budget = Budget(ct);
        return await GetPlansCoreAsync(budget.Token);
    }

    private async Task<PlanListResult> GetPlansCoreAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var complete = false;
        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct);

                foreach (var product in items.Select(i => i.Product))
                {
                    if (product?.Handle is null || product.ArchivedAt is not null) continue;
                    plans.Add(new PlanDto(
                        product.Handle,
                        product.Name ?? product.Handle,
                        (product.PriceInCents ?? 0) / 100m,
                        product.Interval,
                        product.IntervalUnit?.Value,
                        product.RequireCreditCard ?? false));
                }

                if (items.Count < PageSize) { complete = true; break; }
            }
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "ListProductsForProductFamily");
        }

        return new PlanListResult(plans, complete);
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscribeResult> SubscribeAsync(string username, string planHandle, CancellationToken ct)
    {
        using var budget = Budget(ct);
        var token = budget.Token;

        // Cross-operation invariant: the handle must be one of the plans this app offers (the family list), not merely one that exists in Maxio.
        var offered = await GetPlansCoreAsync(token);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (!offered.IsComplete)
                throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "The plan list could not be fully read; try again.");
            throw new SubscriptionException(SubscriptionFailureKind.Rejected, $"Plan '{planHandle}' is not available.");
        }
        if (plan.RequiresPaymentMethod)
            throw new SubscriptionException(SubscriptionFailureKind.Rejected, $"Plan '{planHandle}' requires a payment method, which is not supported.");

        var customerId = await EnsureCustomerAsync(username, token);
        var result = await EnsureSubscriptionAsync(username, plan, customerId, token);
        _logger.LogInformation("Subscribe finished for {User} plan {Plan} subscription {SubscriptionId} already={Already}",
            username, planHandle, result.Subscription.MaxioSubscriptionId, result.AlreadySubscribed);
        return result;
    }

    // -------------------------------------------------------- customer step

    private async Task<int> EnsureCustomerAsync(string username, CancellationToken ct)
    {
        var reference = CustomerReference(username);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var link = await _db.MaxioCustomerLinks.FindAsync(new object[] { username }, ct);
            if (link is null)
            {
                var claim = new MaxioCustomerLink(username, reference);
                if (await TryClaimAsync(claim, ct))              // CLAIM: PK insert before the Maxio write
                    return await CreateCustomerAsync(claim, ct); // SDK call
                continue; // lost the race: reload the winner's row
            }

            if (link.Status == LinkStatus.Linked) return link.MaxioCustomerId!.Value;

            // Claimed or Unknown by someone else: reconcile by reference.
            var existing = await FindCustomerIdAsync(link.Reference, ct);
            if (existing is not null)
            {
                link.MarkLinked(existing.Value);
                await _db.SaveChangesAsync(ct);
                return existing.Value;
            }
            if (link.Status == LinkStatus.Claimed && DateTimeOffset.UtcNow - link.UpdatedAt < StaleClaimAge)
                throw new SubscriptionException(SubscriptionFailureKind.Conflict, "Your account is being set up; try again shortly.");

            // Nothing exists at Maxio and the claim is stale/unknown: release it and claim afresh.
            _db.MaxioCustomerLinks.Remove(link);
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();
        }
        throw new SubscriptionException(SubscriptionFailureKind.Conflict, "Your account is being set up; try again shortly.");
    }

    private async Task<int> CreateCustomerAsync(MaxioCustomerLink claim, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(claim.Username);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
        {
            await ReleaseAsync(claim);
            throw new SubscriptionException(SubscriptionFailureKind.Rejected, "The account has no email address.");
        }

        try
        {
            var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        // ApplicationUser stores no names: the username stands in for the first name.
                        FirstName = claim.Username,
                        LastName = "eShopOnWeb Customer",
                        Email = user.Email!,
                        Reference = claim.Reference,
                    },
                },
            }, NoRetry, ct);

            var id = response.Customer?.Id ?? throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Maxio returned no customer id.");
            claim.MarkLinked(id);
            await _db.SaveChangesAsync(ct);
            return id;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Possibly the reference already exists at Maxio (an earlier lost link): reuse it instead of failing.
            var existing = await FindCustomerIdAsync(claim.Reference, ct);
            if (existing is not null)
            {
                claim.MarkLinked(existing.Value);
                await _db.SaveChangesAsync(ct);
                return existing.Value;
            }
            _logger.LogWarning("Maxio refused CreateCustomer for {User}: HTTP {Status}", claim.Username, (int)ex.StatusCode);
            await ReleaseAsync(claim);
            throw new SubscriptionException(SubscriptionFailureKind.Rejected, "Maxio refused to create the customer.", ex);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            // The write may have landed: settle it by re-reading by reference, else record Unknown for the next request to settle.
            _logger.LogError(ex, "CreateCustomer outcome unknown for {User}; reconciling", claim.Username);
            int? existing = null;
            try { existing = await FindCustomerIdAsync(claim.Reference, ct); }
            catch (SubscriptionException) { /* re-read failed too: stays unknown */ }
            if (existing is not null)
            {
                claim.MarkLinked(existing.Value);
                await _db.SaveChangesAsync(ct);
                return existing.Value;
            }
            claim.MarkUnknown();
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "The outcome of creating your account is not yet known; try again shortly.", ex);
        }
        catch (SdkException ex)
        {
            await ReleaseAsync(claim);
            throw Translate(ex, "CreateCustomer");
        }
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "ReadCustomerByReference");
        }
    }

    // ---------------------------------------------------- subscription step

    private async Task<SubscribeResult> EnsureSubscriptionAsync(string username, PlanDto plan, int customerId, CancellationToken ct)
    {
        var reference = CustomerReference(username) + "-" + plan.Handle;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var enrollment = await _db.SubscriptionEnrollments.FindAsync(new object[] { username, plan.Handle }, ct);
            if (enrollment is null)
            {
                var claim = new SubscriptionEnrollment(username, plan.Handle, reference);
                if (await TryClaimAsync(claim, ct))                 // CLAIM: composite PK insert before the Maxio write
                    return new SubscribeResult(await CreateSubscriptionAsync(claim, plan, customerId, ct), false); // SDK call
                continue;
            }

            if (enrollment.Status == EnrollmentStatus.Active)
                return new SubscribeResult(await ReadDtoAsync(enrollment, plan, ct), true);

            var found = await FindSubscriptionAsync(enrollment.Reference, ct);
            if (found?.Id is not null)
            {
                enrollment.MarkActive(found.Id.Value);
                await _db.SaveChangesAsync(ct);
                return new SubscribeResult(ToDto(found, plan.Handle, plan), true);
            }
            if (enrollment.Status == EnrollmentStatus.Claimed && DateTimeOffset.UtcNow - enrollment.UpdatedAt < StaleClaimAge)
                throw new SubscriptionException(SubscriptionFailureKind.Conflict, "Your subscription is being created; try again shortly.");

            _db.SubscriptionEnrollments.Remove(enrollment);
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();
        }
        throw new SubscriptionException(SubscriptionFailureKind.Conflict, "Your subscription is being created; try again shortly.");
    }

    private async Task<SubscriptionDto> CreateSubscriptionAsync(SubscriptionEnrollment claim, PlanDto plan, int customerId, CancellationToken ct)
    {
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
                        Reference = claim.Reference,
                        // Plans take no card: bill by invoice/remittance rather than automatic card collection.
                        PaymentCollectionMethod = CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var method) ? method : null,
                    },
                },
            }, NoRetry, ct);

            var sub = response.Subscription;
            if (sub?.Id is null)
                throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Maxio returned no subscription.");
            claim.MarkActive(sub.Id.Value);
            await _db.SaveChangesAsync(ct);
            return ToDto(sub, plan.Handle, plan);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var detail = ex.Error.Match(
                onErrorListResponse1: e => string.Join("; ", e.Errors),
                otherwise: _ => "Maxio refused the subscription.");
            _logger.LogWarning("Maxio refused CreateSubscription for {User} plan {Plan}: {Detail}", claim.Username, claim.PlanHandle, detail);
            await ReleaseAsync(claim);
            throw new SubscriptionException(SubscriptionFailureKind.Rejected, detail, ex);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            _logger.LogError(ex, "CreateSubscription outcome unknown for {User} plan {Plan}; reconciling", claim.Username, claim.PlanHandle);
            Subscription? found = null;
            try { found = await FindSubscriptionAsync(claim.Reference, ct); }
            catch (SubscriptionException) { /* re-read failed too: stays unknown */ }
            if (found?.Id is not null)
            {
                claim.MarkActive(found.Id.Value);
                await _db.SaveChangesAsync(ct);
                return ToDto(found, plan.Handle, plan);
            }
            claim.MarkUnknown();
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "The outcome of creating your subscription is not yet known; try again shortly.", ex);
        }
        catch (SdkException ex)
        {
            await ReleaseAsync(claim);
            throw Translate(ex, "CreateSubscription");
        }
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "FindSubscription");
        }
    }

    private async Task<SubscriptionDto> ReadDtoAsync(SubscriptionEnrollment enrollment, PlanDto? plan, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = enrollment.MaxioSubscriptionId!.Value }, cancellationToken: ct);
            return ToDto(response.Subscription, enrollment.PlanHandle, plan);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "ReadSubscription");
        }
    }

    // ------------------------------------------------------ my subscriptions

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string username, CancellationToken ct)
    {
        using var budget = Budget(ct);
        var token = budget.Token;
        var rows = await _db.SubscriptionEnrollments.Where(e => e.Username == username).OrderBy(e => e.PlanHandle).ToListAsync(token);
        var result = new List<SubscriptionDto>();
        foreach (var row in rows)
        {
            // Only ids this app recorded for this user are ever read.
            if (row.Status != EnrollmentStatus.Active)
            {
                // Settle an unresolved write before listing it.
                var found = await FindSubscriptionAsync(row.Reference, token);
                if (found?.Id is null) continue;
                row.MarkActive(found.Id.Value);
                await _db.SaveChangesAsync(token);
            }
            result.Add(await ReadDtoAsync(row, null, token));
        }
        return result;
    }

    // -------------------------------------------------------------- helpers

    private static SubscriptionDto ToDto(Subscription? sub, string planHandle, PlanDto? plan)
    {
        var product = sub?.Product;
        return new SubscriptionDto(
            product?.Handle ?? planHandle,
            product?.Name ?? plan?.Name,
            product?.PriceInCents is { } cents ? cents / 100m : plan?.Price,
            sub?.State?.Value,
            sub?.NextAssessmentAt,
            sub?.Id);
    }

    private CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.RequestBudgetSeconds));
        return cts;
    }

    private async Task<bool> TryClaimAsync<T>(T entity, CancellationToken ct) where T : class
    {
        _db.Add(entity);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException) // the in-memory provider surfaces a duplicate key as ArgumentException
        {
            _db.ChangeTracker.Clear(); // the store refused the second claim
            return false;
        }
    }

    private async Task ReleaseAsync(object claim)
    {
        _db.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>A write may have landed: connection/timeout failures, 5xx answers, and an unreadable 2xx.</summary>
    private static bool IsUnknownOutcome(Exception ex) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ApiException api => (int)api.StatusCode >= 500 || ((int)api.StatusCode >= 200 && (int)api.StatusCode < 300),
        _ => false,
    };

    private SubscriptionException Translate(Exception ex, string operation)
    {
        var status = (ex as ApiException)?.StatusCode;
        _logger.LogError(ex, "Maxio call {Operation} failed (HTTP {Status})", operation, status is null ? "n/a" : (int)status);
        return new SubscriptionException(SubscriptionFailureKind.Unavailable, "The billing system is currently unavailable.", ex);
    }

    private static string CustomerReference(string username)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(username.Trim().ToLowerInvariant()));
        return "eshop-" + Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}
