using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscribe flow against Maxio Advanced Billing. Order for every write:
/// claim (own store, primary key) → SDK call → record the result.
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PlanPageSize = 50;
    private const int PlanMaxPages = 20;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    // Maxio allows 4 concurrent calls per site (every-request.23).
    private static readonly SemaphoreSlim Gate = new(4, 4);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> userManager, IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanListResult> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var cts = Budget(cancellationToken);
        try
        {
            var plans = new List<SubscriptionPlanDto>();
            var truncated = false;
            for (var page = 1; page <= PlanMaxPages; page++)
            {
                var items = await Sdk(ct => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlanPageSize
                    }, cancellationToken: ct), cts.Token);

                foreach (var p in items.Select(i => i.Product).Where(p => p is { Handle: not null, ArchivedAt: null }))
                {
                    plans.Add(ToPlan(p!));
                }

                if (items.Count < PlanPageSize) break;
                if (page == PlanMaxPages) truncated = true;
            }
            return new PlanListResult(plans, truncated);
        }
        catch (Exception ex) when (ex is not MaxioBillingException and not OperationCanceledException)
        {
            throw Translate(ex, "list plans");
        }
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, string? firstName,
        string? lastName, CancellationToken cancellationToken)
    {
        try
        {
            return await SubscribeCoreAsync(userName, planHandle, firstName, lastName, cancellationToken);
        }
        catch (Exception ex) when (ex is not (MaxioBillingException or DuplicateException or OperationCanceledException))
        {
            throw Translate(ex, "subscribe");
        }
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(string userName, string planHandle, string? firstName,
        string? lastName, CancellationToken cancellationToken)
    {
        using var cts = Budget(cancellationToken);
        var buyer = BuyerId(userName);
        var customerReference = CustomerReference(buyer);

        // Invariant: the plan must be one this application offers (not merely one that exists at Maxio).
        var offered = await ListPlansAsync(cts.Token);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (offered.Truncated)
                throw new MaxioBillingException(503, "The plan could not be verified against the plan catalog; try again later.");
            throw new MaxioBillingException(400, $"Unknown plan '{planHandle}'.");
        }

        var email = await ResolveEmailAsync(userName);
        var (first, last) = Names(email, firstName, lastName);

        var customerId = await EnsureCustomerAsync(buyer, customerReference, email, first, last, cts.Token);
        return await EnsureSubscriptionAsync(buyer, customerId, plan, customerReference, cts.Token);
    }

    private async Task<int> EnsureCustomerAsync(string buyer, string reference, string email, string first,
        string last, CancellationToken ct)
    {
        // CLAIM: primary key on BuyerId; the second claimant's insert is refused by the store.
        var link = new MaxioCustomerLink(buyer);
        _db.MaxioCustomerLinks.Add(link);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception dup) when (IsDuplicateKey(dup))
        {
            _db.Entry(link).State = EntityState.Detached;
            var existing = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.BuyerId == buyer, ct)
                ?? throw new MaxioBillingException(503, "Please retry.");
            if (existing is { Status: ClaimStatus.Recorded, MaxioCustomerId: not null })
                return existing.MaxioCustomerId.Value;
            if (existing.Status == ClaimStatus.Pending)
                throw new DuplicateException("A subscription request for this user is already in progress.");
            // Unknown: an earlier attempt's outcome was never settled; take over and reconcile below.
            existing.MarkPending();
            await _db.SaveChangesAsync(ct);
            link = existing;
        }

        try
        {
            var id = await FindCustomerAsync(reference, ct)
                ?? await CreateCustomerAsync(reference, email, first, last, ct);
            link.MarkRecorded(id);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Maxio customer {CustomerId} linked", id);
            return id;
        }
        catch (Exception ex)
        {
            return await SettleCustomerFailureAsync(link, reference, ex);
        }
    }

    private async Task<int> SettleCustomerFailureAsync(MaxioCustomerLink link, string reference, Exception ex)
    {
        var failure = ex as MaxioBillingException ?? (ex is OperationCanceledException ? null : Translate(ex, "create customer"));
        if (failure is { IsAmbiguousWrite: false })
        {
            // Definite refusal: release the claim so the user can try again.
            _db.MaxioCustomerLinks.Remove(link);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw failure;
        }

        // Unknown outcome: re-read by the reference we sent before reporting anything.
        try
        {
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var found = await FindCustomerAsync(reference, settle.Token);
            if (found is not null)
            {
                link.MarkRecorded(found.Value);
                await _db.SaveChangesAsync(CancellationToken.None);
                return found.Value;
            }
        }
        catch (Exception reread)
        {
            _logger.LogWarning(reread, "Could not reconcile Maxio customer after an unknown outcome");
        }

        link.MarkUnknown();
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogWarning("Maxio customer outcome unknown; claim kept as Unknown for reconciliation");
        if (failure is null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
        throw failure!;
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(string buyer, int customerId,
        SubscriptionPlanDto plan, string customerReference, CancellationToken ct)
    {
        var reference = $"{customerReference}:{plan.Handle}";

        // CLAIM: composite primary key (BuyerId, PlanHandle).
        var claim = new MaxioSubscriptionClaim(buyer, plan.Handle, reference);
        _db.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception dup) when (IsDuplicateKey(dup))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.MaxioSubscriptionClaims
                    .FirstOrDefaultAsync(c => c.BuyerId == buyer && c.PlanHandle == plan.Handle, ct)
                ?? throw new MaxioBillingException(503, "Please retry.");
            if (existing.Status == ClaimStatus.Pending)
                throw new DuplicateException("A subscription request for this plan is already in progress.");
            var known = await FindSubscriptionAsync(customerId, existing.Reference, ct);
            if (known is not null)
            {
                if (existing.Status != ClaimStatus.Recorded && known.Subscription?.Id is int kid)
                {
                    existing.MarkRecorded(kid);
                    await _db.SaveChangesAsync(ct);
                }
                return new SubscribeResult(ToDto(known.Subscription!, plan), false);
            }
            // Unknown and nothing at Maxio: safe to send it now.
            existing.MarkPending();
            await _db.SaveChangesAsync(ct);
            claim = existing;
        }

        try
        {
            // Also covers a process restart (in-memory claims are lost): adopt what Maxio already holds.
            var already = await FindSubscriptionAsync(customerId, reference, ct);
            if (already?.Subscription is { Id: int aid } alreadySub)
            {
                claim.MarkRecorded(aid);
                await _db.SaveChangesAsync(ct);
                return new SubscribeResult(ToDto(alreadySub, plan), false);
            }

            var response = await Sdk(c => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = CollectionMethodFor(_settings)
                        }
                    }
                }, cancellationToken: c), ct);

            var sub = response.Subscription
                ?? throw new MaxioBillingException(502, "Billing system returned no subscription.") { IsAmbiguousWrite = true };
            if (sub.Id is int sid) claim.MarkRecorded(sid);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Maxio subscription {SubscriptionId} created for plan {Plan}", sub.Id, plan.Handle);
            return new SubscribeResult(ToDto(sub, plan), true);
        }
        catch (Exception ex)
        {
            return await SettleSubscriptionFailureAsync(claim, customerId, plan, ex);
        }
    }

    private async Task<SubscribeResult> SettleSubscriptionFailureAsync(MaxioSubscriptionClaim claim, int customerId,
        SubscriptionPlanDto plan, Exception ex)
    {
        var failure = ex as MaxioBillingException ?? (ex is OperationCanceledException ? null : Translate(ex, "create subscription"));
        if (failure is { IsAmbiguousWrite: false })
        {
            _db.MaxioSubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw failure;
        }

        try
        {
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var found = await FindSubscriptionAsync(customerId, claim.Reference, settle.Token);
            if (found?.Subscription is { Id: int fid } sub)
            {
                claim.MarkRecorded(fid);
                await _db.SaveChangesAsync(CancellationToken.None);
                return new SubscribeResult(ToDto(sub, plan), true);
            }
        }
        catch (Exception reread)
        {
            _logger.LogWarning(reread, "Could not reconcile Maxio subscription after an unknown outcome");
        }

        claim.MarkUnknown();
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogWarning("Maxio subscription outcome unknown for plan {Plan}; claim kept as Unknown", plan.Handle);
        if (failure is null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
        throw failure!;
    }

    // -------------------------------------------------------- my subscriptions

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        using var cts = Budget(cancellationToken);
        var buyer = BuyerId(userName);
        try
        {
            var link = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.BuyerId == buyer, cts.Token);
            int? customerId = link is { Status: ClaimStatus.Recorded } ? link.MaxioCustomerId : null;
            customerId ??= await FindCustomerAsync(CustomerReference(buyer), cts.Token);
            if (customerId is null) return Array.Empty<SubscriptionDto>();

            var subs = await Sdk(ct => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: ct), cts.Token);
            return subs.Where(s => s.Subscription is not null).Select(s => ToDto(s.Subscription!, null)).ToList();
        }
        catch (Exception ex) when (ex is not MaxioBillingException and not OperationCanceledException)
        {
            throw Translate(ex, "list subscriptions");
        }
    }

    // ------------------------------------------------------------ SDK calls

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Sdk(c => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c), ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no customer with that reference
        }
    }

    private async Task<int> CreateCustomerAsync(string reference, string email, string first, string last, CancellationToken ct)
    {
        try
        {
            var r = await Sdk(c => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = first,
                        LastName = last,
                        Email = email,
                        Reference = reference
                    }
                }
            }, cancellationToken: c), ct);
            return r.Customer.Id ?? throw new MaxioBillingException(502, "Billing system returned no customer id.") { IsAmbiguousWrite = true };
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            throw new MaxioBillingException(422, "The billing system rejected the customer details.", ex);
        }
    }

    private async Task<SubscriptionResponse?> FindSubscriptionAsync(int customerId, string reference, CancellationToken ct)
    {
        var subs = await Sdk(c => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c), ct);
        return subs.FirstOrDefault(s => string.Equals(s.Subscription?.Reference, reference, StringComparison.Ordinal));
    }

    /// <summary>Runs one SDK call behind the site-wide concurrency gate.</summary>
    private async Task<T> Sdk<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try { return await call(ct); }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var detail = ex.Error.Match(
                onErrorListResponse1: e => string.Join("; ", e.Errors),
                otherwise: raw => "rejected");
            throw new MaxioBillingException(422, "The billing system rejected the subscription: " + detail, ex);
        }
        finally { Gate.Release(); }
    }

    // -------------------------------------------------------------- helpers

    private CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    /// <summary>One place that turns SDK failures into caller-safe errors (never leaks SDK type names).</summary>
    private MaxioBillingException Translate(Exception ex, string operation)
    {
        switch (ex)
        {
            case MaxioBillingException m:
                return m;
            case ResponseDeserializationException r when (int)r.StatusCode is >= 200 and < 300:
                _logger.LogError(ex, "Maxio {Operation}: unreadable success body", operation);
                return new MaxioBillingException(502, "Unexpected response from the billing system.", ex) { IsAmbiguousWrite = true };
            case ApiException a:
                _logger.LogWarning("Maxio {Operation} failed with HTTP {Status}", operation, (int)a.StatusCode);
                var status = (int)a.StatusCode;
                return status switch
                {
                    429 => new MaxioBillingException(503, "Billing system is busy; try again shortly.", ex),
                    >= 500 => new MaxioBillingException(502, "Billing system error.", ex) { IsAmbiguousWrite = true },
                    // 401/403 are OUR credentials; 404/other 4xx are not the caller's doing either.
                    _ => new MaxioBillingException(502, "Billing system rejected the request.", ex)
                };
            case SdkTimeoutException:
                _logger.LogWarning("Maxio {Operation} timed out", operation);
                return new MaxioBillingException(504, "Billing system did not answer in time.", ex) { IsAmbiguousWrite = true };
            case SdkConnectionException:
                _logger.LogWarning("Maxio {Operation} connection failure", operation);
                return new MaxioBillingException(503, "Billing system is unreachable.", ex) { IsAmbiguousWrite = true };
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or rejected");
                return new MaxioBillingException(502, "Billing system is unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected error during Maxio {Operation}", operation);
                return new MaxioBillingException(500, "Unexpected error.", ex);
        }
    }

    private static MaxioAdvancedBilling.Models.Enums.CollectionMethod CollectionMethodFor(MaxioSettings s)
    {
        MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(s.PaymentCollectionMethod.Trim().ToLowerInvariant(), out var m);
        return m!;
    }

    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private static string BuyerId(string userName) => userName.Trim().ToLowerInvariant();

    private static string CustomerReference(string buyer) => "eshop:" + buyer;

    private async Task<string> ResolveEmailAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && userName.Contains('@')) email = userName;
        return string.IsNullOrWhiteSpace(email)
            ? throw new MaxioBillingException(400, "The account has no email address to bill.")
            : email.Trim();
    }

    private static (string First, string Last) Names(string email, string? first, string? last)
    {
        var local = email.Split('@')[0];
        return (string.IsNullOrWhiteSpace(first) ? local : first.Trim(),
                string.IsNullOrWhiteSpace(last) ? "Customer" : last.Trim());
    }

    private static SubscriptionPlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents is long c ? c / 100m : null,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        RequiresPaymentMethod = p.RequireCreditCard == true
    };

    private static SubscriptionDto ToDto(Subscription s, SubscriptionPlanDto? plan)
    {
        var price = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? plan?.PriceInCents;
        return new SubscriptionDto
        {
            Id = s.Id,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle ?? plan?.Handle,
            PlanName = s.Product?.Name ?? plan?.Name,
            PriceInCents = price,
            Price = price is long c ? c / 100m : null,
            Interval = s.Product?.Interval ?? plan?.Interval,
            IntervalUnit = s.Product?.IntervalUnit?.Value ?? plan?.IntervalUnit,
            NextBillingAt = s.NextAssessmentAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            Reference = s.Reference
        };
    }
}
