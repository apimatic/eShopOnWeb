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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The single boundary between the app and Maxio Advanced Billing: plan catalog, subscribe, and read-back.
/// Every Maxio call made for one inbound request shares one total time budget.
/// </summary>
public class MaxioBillingService
{
    /// <summary>Presentation hint only; the plan list itself always comes from Maxio.</summary>
    private const string DefaultPlanHandle = "eshop-pro";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingService> _logger;

    // Writes are never resent by the SDK: this service owns write retries (claim + reconcile).
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(ct);
        try
        {
            return await LoadCatalogAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw BudgetExceeded();
        }
    }

    private async Task<PlanCatalog> LoadCatalogAsync(CancellationToken ct)
    {
        const int perPage = 200;
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        var familyId = "handle:" + _settings.ProductFamilyHandle;

        for (var page = 1; ; page++)
        {
            if (page > _settings.MaxCatalogPages)
            {
                truncated = true; // page cap hit while the provider was still returning data
                break;
            }

            IReadOnlyList<ProductResponse> batch;
            try
            {
                batch = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = familyId, Page = page, PerPage = perPage },
                    cancellationToken: ct);
            }
            catch (Exception ex) when (ex is ApiException or SdkException)
            {
                throw TranslateFailure(ex, "list plans");
            }

            foreach (var item in batch)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                    HasTrial = (p.TrialPriceInCents ?? 0) > 0 || (p.TrialInterval ?? 0) > 0,
                    HasSetupFee = (p.InitialChargeInCents ?? 0) > 0,
                    RequiresPaymentMethod = p.RequireCreditCard ?? false,
                    IsDefault = string.Equals(p.Handle, DefaultPlanHandle, StringComparison.Ordinal),
                });
            }

            if (batch.Count < perPage)
            {
                break;
            }
        }

        return new PlanCatalog(plans, truncated);
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscribeResult> SubscribeAsync(string userId, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(HttpStatusCode.BadRequest, "planHandle is required.");
        }

        using var cts = Budget(ct);
        var t = cts.Token;
        try
        {
            // Cross-operation invariant: the plan must be one this app offers (listed for the configured family).
            var catalog = await LoadCatalogAsync(t);
            var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                throw new BillingException(HttpStatusCode.UnprocessableEntity,
                    catalog.Truncated
                        ? "Plan not found in the (truncated) plan catalog."
                        : $"'{planHandle}' is not an available subscription plan.");
            }

            if (plan.RequiresPaymentMethod)
            {
                throw new BillingException(HttpStatusCode.UnprocessableEntity,
                    "This plan requires a payment method, which this endpoint does not collect.");
            }

            // CLAIM: primary key on UserId; the store refuses the second claimant before Maxio is touched.
            var now = DateTimeOffset.UtcNow;
            var link = new MaxioSubscriptionLink
            {
                UserId = userId,
                PlanHandle = plan.Handle,
                SubscriptionReference = SubscriptionReferenceFor(userId),
                Status = SubscriptionLinkStatus.Claiming,
                CreatedAt = now,
                UpdatedAt = now,
            };
            _db.MaxioSubscriptionLinks.Add(link);
            try
            {
                await _db.SaveChangesAsync(t);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)  // the in-memory provider raises ArgumentException for a duplicate key
            {
                _db.Entry(link).State = EntityState.Detached;
                _logger.LogWarning("Subscribe refused: claim already exists for user {User}", Anon(userId));
                return await ResolveExistingClaimAsync(userId, t);
            }

            _logger.LogInformation("Subscribe claimed for user {User}, plan {Plan}", Anon(userId), plan.Handle);

            try
            {
                var customerId = await EnsureCustomerAsync(userId, t);
                link.MaxioCustomerId = customerId;

                var sub = await CreateSubscriptionAsync(link, t);
                await RecordAsync(link, sub, t);
                _logger.LogInformation("Subscribe completed for user {User}: Maxio subscription {SubscriptionId}", Anon(userId), link.MaxioSubscriptionId);
                return new SubscribeResult(ToDto(link, sub, stale: false), Created: true);
            }
            catch (BillingException ex) when (ex.NothingWritten)
            {
                await ReleaseClaimAsync(link);
                throw;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Budget exhausted mid-flight: the claim stays; a stale claim is reconciled by re-reading Maxio.
            throw BudgetExceeded();
        }
    }

    private async Task<int> EnsureCustomerAsync(string userId, CancellationToken ct)
    {
        var existing = await TryReadCustomerAsync(userId, ct);
        if (existing is not null)
        {
            return existing.Value;
        }

        var user = await _userManager.FindByNameAsync(userId);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new BillingException(HttpStatusCode.UnprocessableEntity,
                "Your account has no e-mail address, which is required to create a billing profile.", nothingWritten: true);
        }

        var local = email.Split('@')[0];
        var body = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = local,
                    LastName = "User", // ApplicationUser has no name fields; Maxio requires one
                    Email = email,
                    Reference = userId,
                },
            },
        };

        try
        {
            var created = await _client.Customers.CreateCustomer(body, NoRetry, ct);
            return created.Customer.Id
                ?? throw new BillingException(HttpStatusCode.BadGateway, "Billing provider returned an incomplete customer.", nothingWritten: true);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException && (int)ex.StatusCode is >= 400 and < 500)
        {
            // Definitive refusal. A 422 may mean the reference now exists (lost race): re-read.
            var raced = await TryReadCustomerAsync(userId, ct);
            if (raced is not null)
            {
                return raced.Value;
            }

            _logger.LogWarning("CreateCustomer refused with {Status}", (int)ex.StatusCode);
            var unprocessable = ex.StatusCode == HttpStatusCode.UnprocessableEntity;
            throw new BillingException(
                unprocessable ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.BadGateway,
                unprocessable ? "Billing provider rejected the customer details." : "The billing provider is unavailable.",
                ex, nothingWritten: true);
        }
        catch (Exception ex) when (ex is SdkException or ApiException)
        {
            // Outcome unknown (timeout, connection loss, 5xx, unreadable 2xx): settle by re-reading the reference.
            // Customer ensure is idempotent by reference, so an orphan is harmless; the claim guards the subscription.
            _logger.LogWarning(ex, "CreateCustomer outcome unknown; re-reading by reference");
            var found = await TryReadCustomerAsync(userId, ct);
            if (found is not null)
            {
                return found.Value;
            }

            throw TranslateFailure(ex, "create customer", nothingWritten: true);
        }
    }

    /// <summary>Returns the Maxio customer id for the reference, or null on a definitive miss.</summary>
    private async Task<int?> TryReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is ApiException or SdkException)
        {
            throw TranslateFailure(ex, "read customer", nothingWritten: true);
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(MaxioSubscriptionLink link, CancellationToken ct)
    {
        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = link.PlanHandle,
                    CustomerReference = link.UserId,
                    Reference = link.SubscriptionReference,
                    // No payment method is collected: bill by invoice (remittance) rather than card-on-file.
                    PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                },
            },
        };

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(request, NoRetry, ct);
            if (response.Subscription is null)
            {
                throw new InvalidOperationException("Subscription response had no subscription.");
            }

            return response.Subscription;
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException && (int)ex.StatusCode is >= 400 and < 500)
        {
            var messages = new List<string>();
            if (ex is ApiException<CreateSubscriptionError> typed && typed.Error.TryGetErrorListResponse1(out var list))
            {
                messages.AddRange(list.Errors);
            }

            _logger.LogWarning("CreateSubscription refused with {Status}: {Errors}", (int)ex.StatusCode, string.Join("; ", messages));
            var unprocessable = ex.StatusCode == HttpStatusCode.UnprocessableEntity;
            var text = messages.Count > 0
                ? "Billing provider refused the subscription: " + string.Join("; ", messages)
                : "Billing provider refused the subscription.";
            throw new BillingException(unprocessable ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.BadGateway, text, ex, nothingWritten: true);
        }
        catch (Exception ex) when (ex is SdkException or ApiException or InvalidOperationException)
        {
            // Outcome unknown: settle in this catch by re-reading Maxio by the subscription reference we sent.
            _logger.LogWarning(ex, "CreateSubscription outcome unknown for user {User}; re-reading by reference", Anon(link.UserId));
            var outcome = await FindByReferenceAsync(link.SubscriptionReference, ct);
            if (outcome.Subscription is not null)
            {
                return outcome.Subscription; // it did land: adopt it
            }

            if (outcome.DefinitelyAbsent)
            {
                throw TranslateFailure(ex, "create subscription", nothingWritten: true);
            }

            // Re-read inconclusive: record UNKNOWN (claim is kept); the next read or POST settles it.
            link.Status = SubscriptionLinkStatus.Unknown;
            link.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new BillingException(HttpStatusCode.Accepted,
                "The subscription request may or may not have been processed. Check /api/my-subscriptions shortly.", ex);
        }
    }

    private sealed record FindOutcome(Subscription? Subscription, bool DefinitelyAbsent);

    private async Task<FindOutcome> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return new FindOutcome(r.Subscription, false);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return new FindOutcome(null, true);
        }
        catch (Exception ex) when (ex is ApiException or SdkException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "FindSubscription re-read inconclusive");
            return new FindOutcome(null, false);
        }
    }

    private async Task<SubscribeResult> ResolveExistingClaimAsync(string userId, CancellationToken ct)
    {
        var link = await _db.MaxioSubscriptionLinks.FirstOrDefaultAsync(l => l.UserId == userId, ct);
        if (link is not null && link.Status != SubscriptionLinkStatus.Active && IsSettleable(link))
        {
            await SettleAsync(link, ct);
            link = await _db.MaxioSubscriptionLinks.FirstOrDefaultAsync(l => l.UserId == userId, ct);
        }

        if (link is { Status: SubscriptionLinkStatus.Active })
        {
            return new SubscribeResult(await BuildDtoAsync(link, ct), Created: false);
        }

        throw new BillingException(HttpStatusCode.Conflict, "A subscription request is already in progress; please retry shortly.");
    }

    // ------------------------------------------------------- my subscriptions

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userId, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var t = cts.Token;
        try
        {
            var links = await _db.MaxioSubscriptionLinks.Where(l => l.UserId == userId).ToListAsync(t);
            var result = new List<SubscriptionDto>();
            foreach (var link in links)
            {
                if (link.Status != SubscriptionLinkStatus.Active && IsSettleable(link))
                {
                    await SettleAsync(link, t);
                }

                if (_db.Entry(link).State == EntityState.Detached)
                {
                    continue; // claim was settled as "never created" and removed
                }

                result.Add(link.Status == SubscriptionLinkStatus.Active
                    ? await BuildDtoAsync(link, t)
                    : new SubscriptionDto { PlanHandle = link.PlanHandle, State = "pending" });
            }

            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw BudgetExceeded();
        }
    }

    private bool IsSettleable(MaxioSubscriptionLink link) =>
        link.Status == SubscriptionLinkStatus.Unknown
        || (link.Status == SubscriptionLinkStatus.Claiming
            && DateTimeOffset.UtcNow - link.UpdatedAt > TimeSpan.FromSeconds(_settings.StaleClaimSeconds));

    /// <summary>Re-reads Maxio by reference to settle an Unknown or abandoned claim: adopt it, or release it.</summary>
    private async Task SettleAsync(MaxioSubscriptionLink link, CancellationToken ct)
    {
        var outcome = await FindByReferenceAsync(link.SubscriptionReference, ct);
        if (outcome.Subscription is not null)
        {
            await RecordAsync(link, outcome.Subscription, ct);
            _logger.LogInformation("Settled claim for user {User}: adopted Maxio subscription {Id}", Anon(link.UserId), link.MaxioSubscriptionId);
        }
        else if (outcome.DefinitelyAbsent)
        {
            await ReleaseClaimAsync(link);
            _logger.LogInformation("Settled claim for user {User}: no subscription at Maxio, claim released", Anon(link.UserId));
        }
    }

    private async Task<SubscriptionDto> BuildDtoAsync(MaxioSubscriptionLink link, CancellationToken ct)
    {
        if (link.MaxioSubscriptionId is null)
        {
            return SnapshotDto(link, stale: true);
        }

        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = link.MaxioSubscriptionId.Value }, cancellationToken: ct);
            if (r.Subscription is null)
            {
                return SnapshotDto(link, stale: true);
            }

            ApplySnapshot(link, r.Subscription);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex)
            {
                _logger.LogWarning(ex, "Could not refresh subscription snapshot");
            }

            return ToDto(link, r.Subscription, stale: false);
        }
        catch (Exception ex) when (ex is ApiException or SdkException)
        {
            _logger.LogWarning(ex, "ReadSubscription failed; serving stored snapshot for user {User}", Anon(link.UserId));
            return SnapshotDto(link, stale: true);
        }
    }

    // --------------------------------------------------------------- helpers

    private async Task RecordAsync(MaxioSubscriptionLink link, Subscription sub, CancellationToken ct)
    {
        link.Status = SubscriptionLinkStatus.Active;
        link.MaxioSubscriptionId = sub.Id;
        link.MaxioCustomerId ??= sub.Customer?.Id;
        ApplySnapshot(link, sub);
        await _db.SaveChangesAsync(ct);
    }

    private static void ApplySnapshot(MaxioSubscriptionLink link, Subscription sub)
    {
        link.SnapshotState = sub.State?.Value;
        link.SnapshotPlanName = sub.Product?.Name ?? link.SnapshotPlanName;
        link.SnapshotPriceInCents = sub.ProductPriceInCents ?? sub.Product?.PriceInCents ?? link.SnapshotPriceInCents;
        link.SnapshotNextBillingAt = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt;
        link.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private static SubscriptionDto ToDto(MaxioSubscriptionLink link, Subscription sub, bool stale) => new()
    {
        PlanHandle = sub.Product?.Handle ?? link.PlanHandle,
        PlanName = sub.Product?.Name ?? link.SnapshotPlanName,
        PriceInCents = sub.ProductPriceInCents ?? sub.Product?.PriceInCents ?? link.SnapshotPriceInCents,
        State = sub.State?.Value ?? link.SnapshotState ?? "unknown",
        NextBillingAt = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt,
        MaxioSubscriptionId = sub.Id ?? link.MaxioSubscriptionId,
        Stale = stale,
    };

    private static SubscriptionDto SnapshotDto(MaxioSubscriptionLink link, bool stale) => new()
    {
        PlanHandle = link.PlanHandle,
        PlanName = link.SnapshotPlanName,
        PriceInCents = link.SnapshotPriceInCents,
        State = link.SnapshotState ?? "unknown",
        NextBillingAt = link.SnapshotNextBillingAt,
        MaxioSubscriptionId = link.MaxioSubscriptionId,
        Stale = stale,
    };

    private async Task ReleaseClaimAsync(MaxioSubscriptionLink link)
    {
        try
        {
            _db.MaxioSubscriptionLinks.Remove(link);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogError(ex, "Failed to release claim for user {User}; it will be reconciled once stale", Anon(link.UserId));
        }
    }

    private CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        return cts;
    }

    private string SubscriptionReferenceFor(string userId) => $"{_settings.ProductFamilyHandle}:{userId}";

    private static BillingException BudgetExceeded() =>
        new(HttpStatusCode.GatewayTimeout, "The billing provider did not answer in time.");

    /// <summary>One mapping from SDK failure kind to caller-facing outcome, used by every call site.</summary>
    private BillingException TranslateFailure(Exception ex, string what, bool nothingWritten = false)
    {
        switch (ex)
        {
            case BillingException be:
                return be;
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Maxio {What}: unreadable response (status {Status})", what, (int)rde.StatusCode);
                return new BillingException(HttpStatusCode.BadGateway, "The billing provider returned an unreadable response.", ex, nothingWritten);
            case ApiException api:
                _logger.LogWarning("Maxio {What} failed with {Status}", what, (int)api.StatusCode);
                // 401/403/429 and other provider-side statuses are our problem, not the caller's.
                return new BillingException(
                    (int)api.StatusCode == 429 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway,
                    "The billing provider is unavailable.", ex, nothingWritten);
            case SdkTimeoutException:
                _logger.LogWarning(ex, "Maxio {What} timed out", what);
                return new BillingException(HttpStatusCode.GatewayTimeout, "The billing provider did not answer in time.", ex, nothingWritten);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or unusable");
                return new BillingException(HttpStatusCode.BadGateway, "The billing provider is not configured correctly.", ex, nothingWritten);
            default:
                _logger.LogWarning(ex, "Maxio {What} failed", what);
                return new BillingException(HttpStatusCode.ServiceUnavailable, "The billing provider is unreachable.", ex, nothingWritten);
        }
    }

    /// <summary>Short stable hash so logs correlate a user without recording the identity itself.</summary>
    private static string Anon(string userId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId)), 0, 4);
}
