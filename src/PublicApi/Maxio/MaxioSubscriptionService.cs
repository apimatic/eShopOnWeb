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
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlansResult(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);
public record SubscribeResult(SubscriptionDto Subscription, bool Created);

/// <summary>
/// Single boundary in front of the Maxio SDK: plan listing, idempotent subscribe, my-subscriptions.
/// Every SDK failure is converted to <see cref="MaxioServiceException"/>.
/// </summary>
public class MaxioSubscriptionService
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioSubscriptionService> _log;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioSubscriptionService> log)
    {
        _client = client;
        _settings = settings;
        _db = db;
        _users = users;
        _log = log;
    }

    // ---------- public operations (each bounded by one total budget) ----------

    public Task<PlansResult> ListPlansAsync(CancellationToken ct) => Bounded(ListPlansCore, ct);

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Bounded<IReadOnlyList<SubscriptionDto>>(async t =>
        {
            var plans = await ListPlansCore(t);
            var offered = plans.Plans.Select(p => p.Handle).ToHashSet(StringComparer.Ordinal);
            var customerId = await FindCustomerId(CustomerReference(userName), t);
            if (customerId is null) return Array.Empty<SubscriptionDto>();

            var list = await Guard(() => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: t));
            return list.Select(r => r.Subscription)
                .Where(s => s?.Product?.Handle is not null && offered.Contains(s.Product.Handle))
                .Select(s => ToDto(s!))
                .ToList();
        }, ct);

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Bounded(t => SubscribeCore(userName, planHandle, t), ct);

    // ---------- plans ----------

    private async Task<PlansResult> ListPlansCore(CancellationToken ct)
    {
        const int perPage = 200;
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var products = await Guard(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = perPage
                }, cancellationToken: ct));

            foreach (var pr in products)
            {
                var p = pr.Product;
                if (p.ArchivedAt is not null || string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value
                });
            }
            if (products.Count < perPage) break;
            if (page >= _settings.MaxPlanPages) { truncated = true; break; }
        }
        return new PlansResult(plans, truncated);
    }

    // ---------- subscribe ----------

    private async Task<SubscribeResult> SubscribeCore(string userName, string planHandle, CancellationToken ct)
    {
        // Invariant: planHandle must be one this application offers (read from the family listing).
        var plans = await ListPlansCore(ct);
        var plan = plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (plans.Truncated)
                throw new MaxioServiceException(MaxioFailureKind.Unavailable, "Plan list could not be fully read; try again later.");
            throw new MaxioServiceException(MaxioFailureKind.PlanNotFound, "Unknown subscription plan.");
        }

        var user = await _users.FindByNameAsync(userName)
                   ?? throw new MaxioServiceException(MaxioFailureKind.UserNotFound, "User not found.");
        var email = user.Email ?? user.UserName ?? userName;

        var customerRef = CustomerReference(userName);
        var subRef = SubscriptionReference(userName, planHandle);

        // claim -> SDK call -> record result
        var claim = new SubscriptionClaim
        {
            SubscriptionReference = subRef,
            CustomerReference = customerRef,
            PlanHandle = planHandle,
            Status = SubscriptionClaimStatus.InProgress,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
        _db.SubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.SubscriptionClaims.AsNoTracking()
                .FirstOrDefaultAsync(c => c.SubscriptionReference == subRef, ct);
            if (existing is null) throw; // not a key conflict
            return await ReplayAsync(existing, ct);
        }

        _log.LogInformation("Subscribe claim taken for plan {Plan} ref {Ref}", planHandle, subRef);
        return await ExecuteAsync(claim, email, ct);
    }

    private async Task<SubscribeResult> ReplayAsync(SubscriptionClaim existing, CancellationToken ct)
    {
        if (existing.Status == SubscriptionClaimStatus.Completed && existing.MaxioSubscriptionId is int id)
        {
            _log.LogInformation("Subscribe replay for ref {Ref}: completed", existing.SubscriptionReference);
            var sub = await Guard(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
            return new SubscribeResult(ToDto(sub.Subscription!), false);
        }

        var stale = DateTime.UtcNow - existing.UpdatedAtUtc > StaleClaimAge;
        if (existing.Status == SubscriptionClaimStatus.InProgress && !stale)
            throw new MaxioServiceException(MaxioFailureKind.InProgress, "This subscription request is already being processed.");

        // Unknown or stale InProgress: settle against Maxio by the reference we sent.
        var found = await FindSubscriptionByReference(existing.SubscriptionReference, ct);
        if (found is not null)
        {
            await SetClaim(existing.SubscriptionReference, SubscriptionClaimStatus.Completed,
                found.Customer?.Id, found.Id, ct);
            return new SubscribeResult(ToDto(found), false);
        }
        // Maxio definitively has nothing: the earlier write did not land. Release the stale claim so a retry starts clean.
        await DeleteClaim(existing.SubscriptionReference, ct);
        throw new MaxioServiceException(MaxioFailureKind.InvalidRequest,
            "A previous attempt did not complete and has been cleared; please retry.");
    }

    private async Task<SubscribeResult> ExecuteAsync(SubscriptionClaim claim, string email, CancellationToken ct)
    {
        int customerId;
        try
        {
            customerId = await EnsureCustomer(claim.CustomerReference, email, ct);
        }
        catch (MaxioServiceException ex) when (ex.Kind != MaxioFailureKind.Unknown)
        {
            await DeleteClaim(claim.SubscriptionReference, CancellationToken.None); // refused before anything was created
            throw;
        }
        catch (Exception)
        {
            await SetClaim(claim.SubscriptionReference, SubscriptionClaimStatus.Unknown, null, null, CancellationToken.None);
            throw;
        }

        Subscription created;
        try
        {
            var resp = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = claim.PlanHandle,
                            CustomerId = customerId,
                            Reference = claim.SubscriptionReference,
                            PaymentCollectionMethod = CollectionMethod()
                        }
                    }
                }, NoRetry, ct);
            created = resp.Subscription ?? throw new MaxioServiceException(MaxioFailureKind.Unknown,
                "Subscription outcome could not be confirmed.");
        }
        catch (SdkConnectionException ex)
        {
            // Ambiguous write: re-read by the reference we sent before reporting anything.
            Subscription? found = null;
            try { found = await FindSubscriptionByReference(claim.SubscriptionReference, CancellationToken.None); }
            catch (MaxioServiceException) { /* still unknown */ }
            if (found is null)
            {
                await SetClaim(claim.SubscriptionReference, SubscriptionClaimStatus.Unknown, customerId, null, CancellationToken.None);
                _log.LogError(ex, "CreateSubscription outcome unknown for ref {Ref}", claim.SubscriptionReference);
                throw new MaxioServiceException(MaxioFailureKind.Unknown,
                    "The subscription may have been created; its status will be settled on retry.", null, ex);
            }
            created = found;
        }
        catch (OperationCanceledException)
        {
            await SetClaim(claim.SubscriptionReference, SubscriptionClaimStatus.Unknown, customerId, null, CancellationToken.None);
            throw;
        }
        catch (MaxioServiceException)
        {
            await SetClaim(claim.SubscriptionReference, SubscriptionClaimStatus.Unknown, customerId, null, CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            var mapped = Translate(ex);
            if (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300)
                await SetClaim(claim.SubscriptionReference, SubscriptionClaimStatus.Unknown, customerId, null, CancellationToken.None);
            else
                await DeleteClaim(claim.SubscriptionReference, CancellationToken.None); // Maxio refused
            throw mapped;
        }

        await SetClaim(claim.SubscriptionReference, SubscriptionClaimStatus.Completed, customerId, created.Id, CancellationToken.None);

        // Confirm plan/price/state/next billing date from Maxio; fall back to the create response.
        var final = created;
        if (created.Id is int sid)
        {
            try
            {
                var read = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = sid }, cancellationToken: ct);
                final = read.Subscription ?? created;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "ReadSubscription confirm failed for {Id}; using create response", sid);
            }
        }
        _log.LogInformation("Subscribed: Maxio subscription {Id} plan {Plan}", final.Id, claim.PlanHandle);
        return new SubscribeResult(ToDto(final), true);
    }

    private MaxioAdvancedBilling.Models.Enums.CollectionMethod? CollectionMethod() =>
        MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var m) ? m : null;

    // ---------- customer ----------

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private async Task<int> EnsureCustomer(string reference, string email, CancellationToken ct)
    {
        var id = await FindCustomerId(reference, ct);
        if (id is not null) return id.Value;

        var local = email.Split('@')[0];
        try
        {
            var resp = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                        LastName = "Customer",
                        Email = email,
                        Reference = reference
                    }
                }
            }, NoRetry, ct);
            return resp.Customer.Id ?? throw new MaxioServiceException(MaxioFailureKind.Unavailable, "Customer id missing from Maxio response.");
        }
        catch (MaxioServiceException) { throw; }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException<CreateCustomerError>)
        {
            // Ambiguous (connection) or duplicate-reference (422): re-read by reference.
            int? again = null;
            try { again = await FindCustomerId(reference, CancellationToken.None); }
            catch (MaxioServiceException) { }
            if (again is not null) return again.Value;
            if (ex is SdkConnectionException)
                throw new MaxioServiceException(MaxioFailureKind.Unknown, "Customer creation outcome unknown.", null, ex);
            throw Translate(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private async Task<Subscription?> FindSubscriptionByReference(string reference, CancellationToken ct)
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    // ---------- claim helpers ----------

    private async Task SetClaim(string reference, SubscriptionClaimStatus status, int? customerId, int? subscriptionId, CancellationToken ct)
    {
        var row = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.SubscriptionReference == reference, ct);
        if (row is null) return;
        row.Status = status;
        row.MaxioCustomerId = customerId ?? row.MaxioCustomerId;
        row.MaxioSubscriptionId = subscriptionId ?? row.MaxioSubscriptionId;
        row.UpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private async Task DeleteClaim(string reference, CancellationToken ct)
    {
        var row = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.SubscriptionReference == reference, ct);
        if (row is null) return;
        _db.SubscriptionClaims.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    // ---------- plumbing ----------

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.RequestBudgetSeconds));
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioServiceException(MaxioFailureKind.Timeout, "Billing service did not respond in time.");
        }
    }

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not MaxioServiceException) { throw Translate(ex); }
    }

    private MaxioServiceException Translate(Exception ex)
    {
        switch (ex)
        {
            case MaxioServiceException m:
                return m;
            case ApiException<CreateSubscriptionError> cs:
                _log.LogWarning("Maxio CreateSubscription returned {Status}", (int)cs.StatusCode);
                return FromStatus((int)cs.StatusCode, ex, DescribeCreateSubscription(cs));
            case ApiException<CreateCustomerError> cc:
                _log.LogWarning("Maxio CreateCustomer returned {Status}", (int)cc.StatusCode);
                return FromStatus((int)cc.StatusCode, ex, "Customer could not be created.");
            case ApiException api: // typed Case A/B, and ResponseDeserializationException
                _log.LogWarning("Maxio call failed with {Status}: {Msg}", (int)api.StatusCode, Truncate(api.Message));
                return FromStatus((int)api.StatusCode, ex, "Billing request was rejected.");
            case SdkTimeoutException:
                _log.LogWarning(ex, "Maxio attempt timed out");
                return new MaxioServiceException(MaxioFailureKind.Timeout, "Billing service did not respond in time.", null, ex);
            case SdkConnectionException:
                _log.LogWarning(ex, "Maxio unreachable");
                return new MaxioServiceException(MaxioFailureKind.Unavailable, "Billing service is unreachable.", null, ex);
            case AuthSchemeException:
                _log.LogError(ex, "Maxio credentials missing/invalid");
                return new MaxioServiceException(MaxioFailureKind.Unavailable, "Billing service is unavailable.", null, ex);
            default:
                _log.LogError(ex, "Unexpected failure calling Maxio");
                return new MaxioServiceException(MaxioFailureKind.Unavailable, "Billing service is unavailable.", null, ex);
        }
    }

    private static string DescribeCreateSubscription(ApiException<CreateSubscriptionError> ex)
    {
        string? msg = null;
        if (ex.Error.TryGetErrorListResponse1(out var list) && list?.Errors is { Count: > 0 } errs)
            msg = string.Join("; ", errs);
        return string.IsNullOrWhiteSpace(msg) ? "Subscription was rejected by the billing service." : Truncate(msg, 300);
    }

    private static MaxioServiceException FromStatus(int status, Exception inner, string message) => status switch
    {
        422 or 400 or 404 or 409 => new MaxioServiceException(MaxioFailureKind.InvalidRequest, message, status, inner),
        >= 200 and < 300 => new MaxioServiceException(MaxioFailureKind.Unknown, "The billing response could not be processed.", status, inner),
        // 401/403 = our credentials, 429/5xx = unavailable: not the caller's fault
        _ => new MaxioServiceException(MaxioFailureKind.Unavailable, "Billing service is unavailable.", status, inner)
    };

    private static string Truncate(string? s, int max = 200) => s is null ? "" : s.Length <= max ? s : s[..max];

    private static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..32].ToLowerInvariant();
    }

    public static string CustomerReference(string userName) => "eshop-cust-" + Hash(userName.Trim().ToLowerInvariant());
    public static string SubscriptionReference(string userName, string planHandle) =>
        "eshop-sub-" + Hash(userName.Trim().ToLowerInvariant() + "|" + planHandle);

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.CurrentBillingAmountInCents;
        return new SubscriptionDto
        {
            SubscriptionId = s.Id,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = cents,
            Price = cents.HasValue ? cents.Value / 100m : null,
            State = s.State?.Value,
            NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            Reference = s.Reference
        };
    }
}
