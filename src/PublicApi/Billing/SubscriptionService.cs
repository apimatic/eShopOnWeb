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
using Microsoft.eShopWeb.ApplicationCore.Entities.MaxioBilling;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class SubscriptionService : ISubscriptionService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        CatalogContext db, UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanListing> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return await GuardAsync(() => ReadPlansAsync(cts.Token));
    }

    private async Task<PlanListing> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PER_PAGE,
                }, cancellationToken: ct);

            foreach (var item in products)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null) continue;
                var family = p.ProductFamily?.Handle;
                if (family is not null && !string.Equals(family, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
                    continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new SubscriptionPlanDto(p.Handle!, p.Name ?? p.Handle!, p.Description, cents, cents / 100m,
                    p.Interval, p.IntervalUnit?.Value));
            }

            if (products.Count < PER_PAGE) break;
            if (page >= MAX_PAGES) { truncated = true; break; }
        }
        return new PlanListing(plans, truncated);
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();

        using var cts = Bounded(ct);
        return await GuardAsync(async () =>
        {
            var token = cts.Token;

            // Invariant: only plans the configured family offers (fail closed when the listing is cut short).
            var listing = await ReadPlansAsync(token);
            var plan = listing.Plans.FirstOrDefault(p => p.Handle == planHandle);
            if (plan is null)
                throw new BillingException(listing.Truncated ? 503 : 400,
                    listing.Truncated ? "The plan list could not be fully read; try again later."
                                      : $"Unknown plan '{planHandle}'.");

            var user = await _users.FindByNameAsync(userName)
                       ?? throw new BillingException(401, "Unknown user.");
            var customerId = await EnsureCustomerAsync(user, token);
            return await EnsureSubscriptionAsync(user.Id, customerId, plan, token);
        });
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var link = new MaxioCustomerLink { UserId = user.Id, Status = MaxioCustomerLink.PENDING };
        // Claim first (primary key = user id), then talk to Maxio.
        if (!await TryClaimAsync(() => _db.MaxioCustomerLinks.Add(link), ct))
        {
            var existing = await _db.MaxioCustomerLinks.AsNoTracking().FirstAsync(l => l.UserId == user.Id, ct);
            if (existing.MaxioCustomerId is int known) return known;
            var found = await FindCustomerAsync(user.Id, ct);
            if (found is null) throw new BillingException(409, "Customer setup is already in progress; retry shortly.");
            await UpdateCustomerLinkAsync(user.Id, found.Value, ct);
            return found.Value;
        }

        try
        {
            var id = await FindCustomerAsync(user.Id, ct);
            if (id is null)
            {
                var (first, last) = SplitName(user.Email ?? user.UserName ?? user.Id);
                try
                {
                    var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = last,
                                Email = user.Email ?? $"{user.UserName}@example.invalid",
                                Reference = user.Id,
                            }
                        }
                    }, cancellationToken: ct);
                    id = created.Customer.Id;
                }
                catch (Exception ex) when (IsUnknownOutcome(ex))
                {
                    // The write may have landed: settle by re-reading with our reference.
                    id = await FindCustomerAsync(user.Id, ct);
                    if (id is null) throw;
                }
            }
            if (id is null) throw new BillingException(502, "Billing provider returned no customer id.");
            await UpdateCustomerLinkAsync(user.Id, id.Value, ct);
            _logger.LogInformation("Maxio customer {CustomerId} linked to user {UserId}", id, user.Id);
            return id.Value;
        }
        catch
        {
            // Provider refused or the outcome could not be settled: free the claim so a retry can reconcile.
            await ReleaseCustomerClaimAsync(link);
            throw;
        }
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<SubscriptionDto> EnsureSubscriptionAsync(string userId, int customerId, SubscriptionPlanDto plan, CancellationToken ct)
    {
        var reference = $"eshop:{userId}:{plan.Handle}";
        var link = new MaxioSubscriptionLink
        {
            UserId = userId, PlanHandle = plan.Handle, Reference = reference, Status = MaxioSubscriptionLink.PENDING
        };

        // Claim first (primary key = user id + plan handle), then call Maxio.
        if (!await TryClaimAsync(() => _db.MaxioSubscriptionLinks.Add(link), ct))
        {
            // Duplicate request: return what the first one produced (never create a second subscription).
            var existing = await _db.MaxioSubscriptionLinks.AsNoTracking()
                .FirstAsync(l => l.UserId == userId && l.PlanHandle == plan.Handle, ct);
            if (existing.MaxioSubscriptionId is int sid)
                return ToDto(await ReadAsync(sid, ct), plan.Handle);
            var found = await FindByReferenceAsync(existing.Reference, ct);
            if (found?.Id is null) throw new BillingException(409, "A subscription to this plan is already being created; retry shortly.");
            await CompleteSubscriptionLinkAsync(userId, plan.Handle, found.Id.Value, ct);
            return ToDto(found, plan.Handle);
        }

        Subscription sub;
        try
        {
            // The in-memory link store is lost on restart: adopt a subscription Maxio already holds for this reference.
            var already = await FindByReferenceAsync(reference, ct);
            if (already?.Id is not null)
            {
                await CompleteSubscriptionLinkAsync(userId, plan.Handle, already.Id.Value, ct);
                return ToDto(already, plan.Handle);
            }

            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        Reference = reference,
                        PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                    }
                }
            }, cancellationToken: ct);
            sub = response.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            // The write may have landed: settle by re-reading with our reference, before returning.
            Subscription? found;
            try { found = await FindByReferenceAsync(reference, ct); }
            catch (Exception inner) when (inner is not OperationCanceledException)
            {
                _logger.LogWarning(inner, "Could not reconcile subscription {Reference}; leaving claim Pending", reference);
                throw new BillingException(504, "Subscription outcome is unknown; retry to reconcile.", ex);
            }
            if (found?.Id is null)
            {
                await ReleaseSubscriptionClaimAsync(link);
                throw new BillingException(502, "Billing provider did not answer; no subscription was created.", ex);
            }
            sub = found;
        }
        catch
        {
            // Definite refusal (or our own failure before the provider acted): release the claim.
            await ReleaseSubscriptionClaimAsync(link);
            throw;
        }

        await CompleteSubscriptionLinkAsync(userId, plan.Handle, sub.Id!.Value, ct);
        _logger.LogInformation("User {UserId} subscribed to {Plan} (Maxio subscription {SubscriptionId})", userId, plan.Handle, sub.Id);
        return ToDto(sub, plan.Handle);
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        return r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
    }

    // ------------------------------------------------------- my subscriptions

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(userName) ?? throw new BillingException(401, "Unknown user.");
        var rows = await _db.MaxioSubscriptionLinks.AsNoTracking()
            .Where(l => l.UserId == user.Id && l.MaxioSubscriptionId != null).ToListAsync(ct);

        using var cts = Bounded(ct);
        var result = new List<SubscriptionDto>();
        foreach (var row in rows)
        {
            try
            {
                var sub = await GuardAsync(() => ReadAsync(row.MaxioSubscriptionId!.Value, cts.Token));
                result.Add(ToDto(sub, row.PlanHandle));
            }
            catch (BillingException ex)
            {
                _logger.LogWarning(ex, "Could not read subscription {Id}", row.MaxioSubscriptionId);
                result.Add(new SubscriptionDto(row.MaxioSubscriptionId, row.PlanHandle, null, null, null, null, null, "unavailable", null));
            }
        }
        return result;
    }

    // ---------------------------------------------------------------- helpers

    private static SubscriptionDto ToDto(Subscription s, string planHandle) => new(
        s.Id, s.Product?.Handle ?? planHandle, s.Product?.Name, s.Product?.PriceInCents,
        s.Product?.PriceInCents is long c ? c / 100m : null, s.Product?.Interval, s.Product?.IntervalUnit?.Value,
        s.State?.Value ?? "unknown", s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);

    private static (string First, string Last) SplitName(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return ("Shopper", "Customer");
        return (parts[0], parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Customer");
    }

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    /// <summary>The write may have been applied although we saw no usable answer.</summary>
    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException
        || (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300);

    /// <summary>Inserts the claim row; false when the store refuses it because it already exists.</summary>
    private async Task<bool> TryClaimAsync(Action add, CancellationToken ct)
    {
        try
        {
            add();
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task UpdateCustomerLinkAsync(string userId, int maxioId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.MaxioCustomerLinks.FirstAsync(l => l.UserId == userId, ct);
        row.MaxioCustomerId = maxioId;
        row.Status = MaxioCustomerLink.ACTIVE;
        await _db.SaveChangesAsync(ct);
    }

    private async Task CompleteSubscriptionLinkAsync(string userId, string plan, int maxioId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.MaxioSubscriptionLinks.FirstAsync(l => l.UserId == userId && l.PlanHandle == plan, ct);
        row.MaxioSubscriptionId = maxioId;
        row.Status = MaxioSubscriptionLink.ACTIVE;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerLink link)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserId == link.UserId && l.MaxioCustomerId == null);
        if (row is not null) { _db.MaxioCustomerLinks.Remove(row); await _db.SaveChangesAsync(); }
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionLink link)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.MaxioSubscriptionLinks.FirstOrDefaultAsync(l =>
            l.UserId == link.UserId && l.PlanHandle == link.PlanHandle && l.MaxioSubscriptionId == null);
        if (row is not null) { _db.MaxioSubscriptionLinks.Remove(row); await _db.SaveChangesAsync(); }
    }

    /// <summary>The one place SDK failures become caller-safe <see cref="BillingException"/>s.</summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (BillingException) { throw; }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = ex.Error.TryGetErrorListResponse1(out var list) ? string.Join("; ", list.Errors) : null;
            throw Translate(ex, detail);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = ex.Error.TryGetCustomerErrorResponse1(out _) ? "Customer was rejected by the billing provider." : null;
            throw Translate(ex, detail);
        }
        catch (ApiException ex) { throw Translate(ex, null); } // incl. RawError and ResponseDeserializationException
        catch (SdkTimeoutException ex) { throw new BillingException(504, "Billing provider timed out.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "Billing provider unreachable.", ex); }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or not applicable");
            throw new BillingException(502, "Billing provider is unavailable.", ex);
        }
    }

    private BillingException Translate(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio call {Method} {Uri} answered {Status}: {Detail}", ex.Method, ex.RequestUri?.AbsolutePath, status, detail);
        if (ex is ResponseDeserializationException && status is >= 200 and < 300)
            return new BillingException(502, "Billing provider returned a response that could not be processed.", ex);
        // 401/403 = our credentials, 429 = our quota: not the caller's fault.
        if (status is 401 or 403) return new BillingException(502, "Billing provider is unavailable.", ex);
        if (status == 429) return new BillingException(503, "Billing provider is busy; retry later.", ex);
        if (status is >= 400 and < 500) return new BillingException(status == 404 ? 502 : 422, detail ?? "The billing provider rejected the request.", ex);
        return new BillingException(502, "Billing provider failed.", ex);
    }
}
