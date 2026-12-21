using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribe / list use cases. Maxio is the system of record; the only local state is the
/// SubscriptionClaim row that stops a double-submit from reaching Maxio twice.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PlansPerPage = 200;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly CatalogContext _db;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings,
        UserManager<ApplicationUser> userManager, CatalogContext db, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _userManager = userManager;
        _db = db;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<SubscriptionPlansResult> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(_settings.ReadBudgetSeconds, ct);
        try
        {
            return await ListPlansCoreAsync(cts.Token);
        }
        catch (Exception ex) when (ex is SdkException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw Translate(ex, "listing plans");
        }
    }

    private async Task<SubscriptionPlansResult> ListPlansCoreAsync(CancellationToken ct)
    {
        var result = new SubscriptionPlansResult();
        for (var page = 1; page <= _settings.MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlansPerPage,
                    }, cancellationToken: ct);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // configured family does not exist: a deployment fault, never an empty catalog
                throw new SubscriptionException(502, "The configured subscription catalog was not found.", ex);
            }

            foreach (var item in items)
            {
                var p = item.Product;
                if (p is null || string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null) continue;
                result.Plans.Add(new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (items.Count < PlansPerPage) return result;
        }

        result.Truncated = true;
        _logger.LogWarning("Plan listing hit the {Cap}-page cap; result is truncated.", _settings.MaxPlanPages);
        return result;
    }

    // ------------------------------------------------------------- my subs

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct)
    {
        var user = await ResolveUserAsync(userName);
        using var cts = Budget(_settings.ReadBudgetSeconds, ct);
        try
        {
            var customerId = await FindCustomerIdAsync(user.Id, cts.Token);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customerId.Value, cts.Token);
            return subs.Select(ToDto).ToList();
        }
        catch (Exception ex) when (ex is SdkException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw Translate(ex, "listing subscriptions");
        }
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");

        var user = await ResolveUserAsync(userName);
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(422, "The account has no email address, which a subscription requires.");

        using var cts = Budget(_settings.SubscribeBudgetSeconds, ct); // one deadline across every Maxio call
        var token = cts.Token;
        var familyHandle = _settings.ProductFamilyHandle!;

        try
        {
            // I1: the plan must be one this application offers (the live family listing).
            var plans = await ListPlansCoreAsync(token);
            if (!plans.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            {
                if (plans.Truncated) _logger.LogWarning("Plan {Plan} not found in a truncated listing.", planHandle);
                throw new SubscriptionException(400, $"Unknown plan '{planHandle}'.");
            }

            var reference = SubscriptionReference(user.Id, familyHandle);

            // claim -> Maxio calls -> record result
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var claim = new SubscriptionClaim
                {
                    BuyerId = user.Id,
                    ProductFamilyHandle = familyHandle,
                    PlanHandle = planHandle,
                    Status = SubscriptionClaim.Pending,
                    CreatedAt = DateTimeOffset.UtcNow,
                };
                _db.SubscriptionClaims.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(token);   // claim write: the store refuses a second claim
                }
                // SQL Server raises DbUpdateException for the duplicate key; the EF in-memory provider (used when no
                // database is available) raises ArgumentException for the same refusal.
                catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
                {
                    _db.Entry(claim).State = EntityState.Detached;
                    var existing = await _db.SubscriptionClaims.AsNoTracking()
                        .FirstOrDefaultAsync(c => c.BuyerId == user.Id && c.ProductFamilyHandle == familyHandle, token);
                    if (existing is null) continue; // released in between: claim again

                    if (existing.Status == SubscriptionClaim.Completed)
                    {
                        var live = await FindLiveSubscriptionAsync(user.Id, reference, null, token);
                        if (live is not null)
                        {
                            if (!string.Equals(existing.PlanHandle, planHandle, StringComparison.Ordinal)
                                && !string.Equals(live.Product?.Handle, planHandle, StringComparison.Ordinal))
                                throw new DuplicateException($"You already have a subscription to plan '{existing.PlanHandle}'.");
                            return new SubscribeResult { Subscription = ToDto(live), AlreadySubscribed = true };
                        }
                        // previous subscription ended: release the claim and subscribe again
                        await ReleaseClaimAsync(user.Id, familyHandle);
                        continue;
                    }

                    // Pending
                    if (DateTimeOffset.UtcNow - existing.CreatedAt < TimeSpan.FromMinutes(_settings.StaleClaimMinutes))
                        throw new DuplicateException("A subscription request for this account is already in progress.");

                    // stale: reconcile with Maxio before taking over
                    var found = await FindLiveSubscriptionAsync(user.Id, reference, planHandle, token);
                    if (found is not null)
                    {
                        await CompleteClaimAsync(user.Id, familyHandle, found.Product?.Handle ?? planHandle, null, found.Id);
                        return new SubscribeResult { Subscription = ToDto(found), AlreadySubscribed = true };
                    }
                    await ReleaseClaimAsync(user.Id, familyHandle);
                    continue;
                }

                // claim held
                try
                {
                    var customerId = await EnsureCustomerAsync(user, token);
                    var sub = await EnsureSubscriptionAsync(user.Id, customerId, planHandle, reference, token);
                    await CompleteClaimAsync(user.Id, familyHandle, planHandle, customerId, sub.Subscription.SubscriptionId);
                    _logger.LogInformation("User {UserId} subscribed to {Plan} (Maxio subscription {SubscriptionId}).",
                        user.Id, planHandle, sub.Subscription.SubscriptionId);
                    return sub;
                }
                catch (SubscriptionException ex) when (ex.StatusCode != 503)
                {
                    // Maxio definitively refused / nothing was created: free the claim so the user may retry.
                    await ReleaseClaimAsync(user.Id, familyHandle);
                    throw;
                }
                // 503 = unknown outcome: claim stays Pending; stale-claim reconciliation settles it.
            }

            throw new DuplicateException("A subscription request for this account is already in progress.");
        }
        catch (Exception ex) when (ex is SdkException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw Translate(ex, "subscribing");
        }
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(user.Id, ct);
        if (existing is not null) return existing.Value;

        var email = user.Email!;
        var local = email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = local,
                        LastName = "Customer",
                        Email = email,
                        Reference = user.Id,
                    },
                },
            }, NoRetry, ct);
            return created.Customer.Id ?? throw new SubscriptionException(502, "Maxio returned a customer without an id.");
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // possibly raced into existence under our reference: settle by re-reading
            var found = await FindCustomerIdAsync(user.Id, ct);
            if (found is not null) return found.Value;
            var detail = ex.Error.TryGetCustomerErrorResponse1(out var body) ? DescribeErrors(body) : "rejected";
            throw new SubscriptionException(422, $"Maxio rejected the customer: {detail}", ex);
        }
        catch (Exception ex) when (ex is SdkConnectionException or ResponseDeserializationException)
        {
            // unknown outcome: the write may have landed; re-read by the reference we sent
            var found = await FindCustomerIdAsync(user.Id, ct);
            if (found is not null) return found.Value;
            _logger.LogWarning(ex, "CreateCustomer outcome unknown for user {UserId}; claim left pending.", user.Id);
            throw new SubscriptionException(503, "The subscription outcome is unknown; please retry shortly.", ex);
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(string userId, int customerId, string planHandle,
        string reference, CancellationToken ct)
    {
        // Maxio-side reconciliation: never create a second subscription if one is already live.
        var live = await FindLiveSubscriptionAsync(userId, reference, planHandle, ct, customerId);
        if (live is not null) return new SubscribeResult { Subscription = ToDto(live), AlreadySubscribed = true };

        try
        {
            var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        Reference = reference,
                        PaymentCollectionMethod = CollectionMethodOrNull(),
                    },
                },
            }, NoRetry, ct);
            var sub = created.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
            return new SubscribeResult { Subscription = ToDto(sub) };
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var detail = ex.Error.TryGetErrorListResponse1(out var body) ? string.Join("; ", body.Errors) : "rejected";
            throw new SubscriptionException(422, $"Maxio rejected the subscription: {detail}", ex);
        }
        catch (Exception ex) when (ex is SdkConnectionException or ResponseDeserializationException)
        {
            var found = await FindLiveSubscriptionAsync(userId, reference, planHandle, ct, customerId);
            if (found is not null) return new SubscribeResult { Subscription = ToDto(found), AlreadySubscribed = true };
            _logger.LogWarning(ex, "CreateSubscription outcome unknown for user {UserId}; claim left pending.", userId);
            throw new SubscriptionException(503, "The subscription outcome is unknown; please retry shortly.", ex);
        }
    }

    // -------------------------------------------------------------- helpers

    private async Task<int?> FindCustomerIdAsync(string userId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // only an exact 404 means "no such customer"
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    /// <summary>Finds the user's live subscription by our reference (or, when given, by plan handle).</summary>
    private async Task<Subscription?> FindLiveSubscriptionAsync(string userId, string reference, string? planHandle,
        CancellationToken ct, int? customerId = null)
    {
        customerId ??= await FindCustomerIdAsync(userId, ct);
        if (customerId is null) return null;
        var subs = await ListSubscriptionsAsync(customerId.Value, ct);
        return subs.FirstOrDefault(s => IsLive(s) &&
            (s.Reference == reference || (planHandle is not null && s.Product?.Handle == planHandle)))
            ?? (planHandle is null ? subs.FirstOrDefault(s => IsLive(s)) : null);
    }

    private static bool IsLive(Subscription s) =>
        s.State is null || !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired
                             || s.State == SubscriptionState.FailedToCreate);

    private static SubscriptionDto ToDto(Subscription s)
    {
        var price = s.CurrentBillingAmountInCents ?? s.ProductPriceInCents;
        return new SubscriptionDto
        {
            SubscriptionId = s.Id,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = price,
            Price = price.HasValue ? price.Value / 100m : null,
            State = s.State?.Value,
            NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        };
    }

    private CollectionMethod? CollectionMethodOrNull() =>
        CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var m) ? m : null;

    private static string SubscriptionReference(string userId, string family) => $"eshop-{family}-{userId}";

    private async Task<ApplicationUser> ResolveUserAsync(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "The authenticated user was not found.");
    }

    private async Task CompleteClaimAsync(string userId, string family, string plan, int? customerId, int? subscriptionId)
    {
        var claim = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.BuyerId == userId && c.ProductFamilyHandle == family);
        if (claim is null) return;
        claim.Status = SubscriptionClaim.Completed;
        claim.PlanHandle = plan;
        claim.MaxioCustomerId = customerId ?? claim.MaxioCustomerId;
        claim.MaxioSubscriptionId = subscriptionId;
        await _db.SaveChangesAsync();
    }

    private async Task ReleaseClaimAsync(string userId, string family)
    {
        var claim = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.BuyerId == userId && c.ProductFamilyHandle == family);
        if (claim is null) return;
        _db.SubscriptionClaims.Remove(claim);
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { /* someone else already released it */ }
    }

    private static string DescribeErrors(CustomerErrorResponse1? body)
    {
        if (body?.Errors is null) return "rejected";
        try { return System.Text.Json.JsonSerializer.Serialize(body.Errors); }
        catch (Exception) { return "rejected"; }
    }

    private static CancellationTokenSource Budget(int seconds, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return cts;
    }

    /// <summary>Single place where SDK failures become caller-facing failures (no SDK text leaks).</summary>
    private SubscriptionException Translate(Exception ex, string action)
    {
        switch (ex)
        {
            case ApiException api:
                _logger.LogWarning(ex, "Maxio answered {Status} while {Action}.", (int)api.StatusCode, action);
                var s = (int)api.StatusCode;
                if (s == 401 || s == 403) return new SubscriptionException(502, "The billing provider is unavailable.", ex);
                if (s == 429) return new SubscriptionException(503, "The billing provider is busy; retry shortly.", ex);
                if (s == 422) return new SubscriptionException(422, "The billing provider rejected the request.", ex);
                return new SubscriptionException(502, "The billing provider returned an unexpected response.", ex);
            case OperationCanceledException:
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogWarning(ex, "Maxio unreachable while {Action}.", action);
                return new SubscriptionException(503, "The billing provider did not answer; retry shortly.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials unusable while {Action}.", action);
                return new SubscriptionException(502, "The billing provider is unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected Maxio SDK failure while {Action}.", action);
                return new SubscriptionException(502, "The billing provider failed.", ex);
        }
    }
}
