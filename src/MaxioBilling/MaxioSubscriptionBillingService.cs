using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>
/// Subscription billing with Maxio Advanced Billing as the system of record.
/// <para>
/// Every write follows claim → SDK call → record: a primary-key row in the application's own store is
/// inserted before Maxio is called, so a double-click or a racing instance is refused by the store,
/// never by luck. A write whose outcome is unknown (timeout, dropped connection, unreadable 2xx) is
/// settled by looking it up in Maxio by the reference this application sent, never reported as failed.
/// </para>
/// </summary>
internal sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Total time a subscribe request may spend on Maxio (it chains up to six calls).</summary>
    internal static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(60);

    /// <summary>Total time a read endpoint may spend on Maxio.</summary>
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);

    /// <summary>Budget for settling an unknown write and recording the result, independent of the caller.</summary>
    internal static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(15);

    /// <summary>
    /// A pending claim older than this belongs to a request that can no longer be running
    /// (well beyond <see cref="SubscribeBudget"/>), so it may be taken over after re-reading Maxio.
    /// </summary>
    internal static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(3);

    /// <summary>Tolerance between our clock and Maxio's when matching a subscription to a claim by time.</summary>
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan CatalogCacheTtl = TimeSpan.FromSeconds(60);

    private readonly MaxioBillingGateway _gateway;
    private readonly ClaimStore _claims;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioBillingGateway gateway,
        ClaimStore claims,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        TimeProvider clock,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _cache = cache;
        _settings = settings.Value;
        _clock = clock;
        _logger = logger;
    }

    private string FamilyHandle => _settings.ProductFamilyHandle!.Trim();

    // =================================================================== plans

    public Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default) =>
        WithinBudgetAsync(ReadBudget, cancellationToken, LoadCatalogAsync);

    private async Task<SubscriptionPlanCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio:plans:{FamilyHandle}";
        if (_cache.TryGetValue(cacheKey, out SubscriptionPlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var (products, truncated) = await _gateway.ListFamilyProductsAsync(FamilyHandle, cancellationToken);

        var plans = products
            .Where(p => p.ArchivedAt is null)
            .Where(p => !string.IsNullOrWhiteSpace(p.Handle))
            // We queried by family; drop anything Maxio reports as belonging to another family.
            .Where(p => p.ProductFamily?.Handle is null
                        || string.Equals(p.ProductFamily.Handle, FamilyHandle, StringComparison.Ordinal))
            // Subscribe never captures a card, so a plan that requires one cannot be offered.
            .Where(p => p.RequireCreditCard != true)
            .Select(p => new SubscriptionPlan(
                Handle: p.Handle!,
                Name: p.Name ?? p.Handle!,
                Description: p.Description,
                PriceInCents: p.PriceInCents ?? 0,
                Interval: p.Interval,
                IntervalUnit: p.IntervalUnit?.Value))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.Ordinal)
            .ToList();

        var catalog = new SubscriptionPlanCatalog(FamilyHandle, plans, truncated);
        _cache.Set(cacheKey, catalog, CatalogCacheTtl);
        return catalog;
    }

    // =================================================================== subscribe

    public Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string productHandle, CancellationToken cancellationToken = default) =>
        WithinBudgetAsync(SubscribeBudget, cancellationToken, ct => SubscribeCoreAsync(customer, productHandle.Trim(), ct));

    private async Task<SubscribeResult> SubscribeCoreAsync(BillingCustomer customer, string productHandle, CancellationToken ct)
    {
        // Cross-operation invariant: the handle must be one the catalog offers, checked before any claim or write.
        var catalog = await LoadCatalogAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, productHandle, StringComparison.Ordinal))
                   ?? throw new SubscriptionPlanNotFoundException(productHandle);

        var reference = CustomerReference(customer);

        // DUPLICATE CLAIMS #2 — claim the (shopper, plan) enrollment before anything reaches Maxio.
        var claim = await ClaimEnrollmentAsync(reference, plan.Handle, ct);
        if (claim.Resolved is not null)
        {
            return claim.Resolved;
        }

        var enrollment = claim.Enrollment!;
        int customerId;
        Subscription? existing;
        try
        {
            customerId = await EnsureCustomerAsync(customer, reference, ct);

            // A live subscription to this plan may exist without a local row (the in-memory store does not
            // survive a restart, or it was created elsewhere): adopt it instead of creating a second one.
            var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customerId, ct);
            existing = subscriptions
                .Where(s => s.Id is not null && MaxioBillingGateway.IsLive(s)
                            && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefault();
        }
        catch
        {
            // Nothing was sent to CreateSubscription: give the claim back so the shopper can retry.
            await ReleaseAsync(enrollment);
            throw;
        }

        if (existing is not null)
        {
            enrollment.MarkActive(existing.Id!.Value);
            await RecordAsync(enrollment);
            return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, plan.Handle, MaxioBillingGateway.ToDetails(existing));
        }

        var write = await _gateway.CreateSubscriptionAsync(customerId, plan.Handle, enrollment.EnrollmentReference, ct);
        switch (write.Status)
        {
            case WriteStatus.Succeeded:
                enrollment.MarkActive(write.Value!.Id!.Value);
                await RecordAsync(enrollment);
                _logger.LogInformation("Subscribed {CustomerReference} to {ProductHandle}: Maxio subscription {SubscriptionId}.",
                    reference, plan.Handle, write.Value.Id);
                return new SubscribeResult(SubscribeOutcome.Created, plan.Handle, MaxioBillingGateway.ToDetails(write.Value));

            case WriteStatus.Rejected:
                await ReleaseAsync(enrollment);
                throw new BillingRequestRejectedException(write.ProviderStatusCode ?? 422, write.ErrorMessages, write.Exception);

            case WriteStatus.NotApplied:
                await ReleaseAsync(enrollment);
                throw new BillingUnavailableException("The billing system could not take the subscription right now. Please try again.",
                    write.ProviderStatusCode, write.Exception);

            default:
                // UNKNOWN OUTCOMES — the create may have landed. Settle it here, before answering.
                return await SettleUnknownCreateAsync(enrollment, customerId, plan.Handle);
        }
    }

    private async Task<SubscribeResult> SettleUnknownCreateAsync(SubscriptionEnrollment enrollment, int customerId, string productHandle)
    {
        using var settle = new CancellationTokenSource(SettleBudget);
        var (state, subscription) = await SettleEnrollmentAsync(enrollment, customerId, settle.Token);
        if (state == SettleState.Found)
        {
            enrollment.MarkActive(subscription!.Id!.Value);
            await RecordAsync(enrollment);
            _logger.LogInformation("Settled unknown CreateSubscription for {EnrollmentReference}: subscription {SubscriptionId} exists.",
                enrollment.EnrollmentReference, subscription.Id);
            return new SubscribeResult(SubscribeOutcome.Created, productHandle, MaxioBillingGateway.ToDetails(subscription));
        }

        // Not confirmed either way: keep the claim as Unknown so no later request creates a duplicate;
        // the next subscribe or my-subscriptions call settles it by reference.
        enrollment.MarkUnknown();
        await RecordAsync(enrollment);
        _logger.LogWarning("CreateSubscription outcome for {EnrollmentReference} is unknown ({SettleState}); recorded for settlement.",
            enrollment.EnrollmentReference, state);
        return new SubscribeResult(SubscribeOutcome.PendingConfirmation, productHandle, null);
    }

    private sealed record EnrollmentClaim(SubscriptionEnrollment? Enrollment, SubscribeResult? Resolved);

    private async Task<EnrollmentClaim> ClaimEnrollmentAsync(string customerReference, string productHandle, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var key = SubscriptionEnrollment.BuildKey(customerReference, productHandle);

        // FindAsync also sees an enrollment this request already tracks; only a missing row is claimed by insert.
        var existing = await _claims.Db.SubscriptionEnrollments.FindAsync(new object[] { key }, ct);
        if (existing is null)
        {
            var fresh = new SubscriptionEnrollment(customerReference, productHandle, now);
            if (await _claims.TryInsertAsync(fresh, ct))
            {
                return new EnrollmentClaim(fresh, null);
            }

            // The store refused our claim: another request owns (or owned) this enrollment.
            existing = await _claims.Db.SubscriptionEnrollments.FindAsync(new object[] { key }, ct);
        }

        if (existing is null)
        {
            // Released between our insert and our read; the shopper can simply retry.
            throw new SubscriptionInProgressException("A subscription request for this plan just finished. Please retry.");
        }

        switch (existing.Status)
        {
            case SubscriptionEnrollmentStatus.Active:
            {
                var current = await _gateway.ReadSubscriptionAsync(existing.BillingSubscriptionId!.Value, ct);
                if (current is not null && MaxioBillingGateway.IsLive(current))
                {
                    return new EnrollmentClaim(null, new SubscribeResult(
                        SubscribeOutcome.AlreadySubscribed, productHandle, MaxioBillingGateway.ToDetails(current)));
                }

                // The recorded subscription has ended: re-subscribing is allowed.
                return await TakeOverAsync(existing, now, ct);
            }

            case SubscriptionEnrollmentStatus.Pending when now - existing.ClaimedAt < StaleClaimAge:
                throw new SubscriptionInProgressException("A subscription request for this plan is already in progress.");

            default:
            {
                // Unknown, or a Pending claim whose request died: find out what Maxio holds before anything else.
                var customerId = await LinkedCustomerIdAsync(customerReference, ct);
                var (state, subscription) = await SettleEnrollmentAsync(existing, customerId, ct);
                if (state == SettleState.Found)
                {
                    existing.MarkActive(subscription!.Id!.Value);
                    await RecordAsync(existing);
                    return new EnrollmentClaim(null, new SubscribeResult(
                        SubscribeOutcome.AlreadySubscribed, productHandle, MaxioBillingGateway.ToDetails(subscription)));
                }

                if (state == SettleState.NotFound && now - existing.ClaimedAt >= StaleClaimAge)
                {
                    // Maxio holds nothing for the old reference and no request can still be sending it.
                    return await TakeOverAsync(existing, now, ct);
                }

                return new EnrollmentClaim(null, new SubscribeResult(SubscribeOutcome.PendingConfirmation, productHandle, null));
            }
        }
    }

    private async Task<EnrollmentClaim> TakeOverAsync(SubscriptionEnrollment existing, DateTimeOffset now, CancellationToken ct)
    {
        existing.Reclaim(now);
        if (!await _claims.TrySaveAsync(existing, ct))
        {
            throw new SubscriptionInProgressException("A subscription request for this plan is already in progress.");
        }

        return new EnrollmentClaim(existing, null);
    }

    // =================================================================== customer

    /// <summary>
    /// Returns the Maxio customer id for the shopper, creating the customer only when Maxio has none for
    /// the shopper's reference. Guarded by DUPLICATE CLAIMS #1.
    /// </summary>
    private async Task<int> EnsureCustomerAsync(BillingCustomer customer, string reference, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        // FindAsync also sees a link this request already tracks (e.g. a second plan in the same scope).
        var link = await _claims.Db.BillingCustomerLinks.FindAsync(new object[] { reference }, ct);
        var claimed = false;
        if (link is null)
        {
            link = new BillingCustomerLink(reference, now);
            claimed = await _claims.TryInsertAsync(link, ct);
            if (!claimed)
            {
                link = await _claims.Db.BillingCustomerLinks.FindAsync(new object[] { reference }, ct);
            }
        }

        if (!claimed)
        {
            if (link is null)
            {
                throw new SubscriptionInProgressException("Your billing account is being set up. Please retry.");
            }

            if (link is { Status: BillingCustomerLinkStatus.Linked, BillingCustomerId: int linkedId })
            {
                return linkedId;
            }

            if (now - link.ClaimedAt < StaleClaimAge)
            {
                throw new SubscriptionInProgressException("Your billing account is being set up. Please retry.");
            }

            // A claim left by a request that died: take it over (the lookup below runs before any create).
            link.Reclaim(now);
            if (!await _claims.TrySaveAsync(link, ct))
            {
                throw new SubscriptionInProgressException("Your billing account is being set up. Please retry.");
            }
        }

        try
        {
            var customerId = await _gateway.FindCustomerIdByReferenceAsync(reference, ct)
                             ?? await CreateCustomerAsync(customer, reference, ct);
            link.MarkLinked(customerId);
            await RecordAsync(link);
            return customerId;
        }
        catch
        {
            // Releasing is always safe here: Maxio allows one customer per reference and every attempt looks
            // the reference up before creating, so a customer that did land is found, never duplicated.
            await ReleaseAsync(link);
            throw;
        }
    }

    private async Task<int> CreateCustomerAsync(BillingCustomer customer, string reference, CancellationToken ct)
    {
        var (firstName, lastName) = DeriveNames(customer);
        var write = await _gateway.CreateCustomerAsync(reference, firstName, lastName, customer.Email, ct);
        switch (write.Status)
        {
            case WriteStatus.Succeeded:
                _logger.LogInformation("Created Maxio customer {CustomerId} for {CustomerReference}.", write.Value, reference);
                return write.Value;

            case WriteStatus.Rejected:
            {
                // A 422 can mean another instance created this reference first: re-read before failing.
                var raced = await _gateway.FindCustomerIdByReferenceAsync(reference, ct);
                return raced ?? throw new BillingRequestRejectedException(write.ProviderStatusCode ?? 422, write.ErrorMessages, write.Exception);
            }

            case WriteStatus.NotApplied:
                throw new BillingUnavailableException("The billing system could not set up your account right now. Please try again.",
                    write.ProviderStatusCode, write.Exception);

            default:
            {
                // UNKNOWN OUTCOMES — CreateCustomer may have landed: settle by its unique reference.
                using var settle = new CancellationTokenSource(SettleBudget);
                int? found;
                try
                {
                    found = await _gateway.FindCustomerIdByReferenceAsync(reference, settle.Token);
                }
                catch (Exception ex) when (ex is BillingUnavailableException or OperationCanceledException)
                {
                    _logger.LogWarning(ex, "CreateCustomer outcome for {CustomerReference} could not be confirmed.", reference);
                    throw new BillingUnavailableException("The billing system did not confirm your account. Please try again.", null, write.Exception);
                }

                if (found is int id)
                {
                    _logger.LogInformation("Settled unknown CreateCustomer for {CustomerReference}: customer {CustomerId} exists.", reference, id);
                    return id;
                }

                throw new BillingUnavailableException("The billing system did not confirm your account. Please try again.", null, write.Exception);
            }
        }
    }

    private async Task<int?> LinkedCustomerIdAsync(string reference, CancellationToken ct)
    {
        var link = await _claims.Db.BillingCustomerLinks.AsNoTracking()
            .SingleOrDefaultAsync(l => l.CustomerReference == reference, ct);
        return link is { Status: BillingCustomerLinkStatus.Linked } ? link.BillingCustomerId : null;
    }

    // =================================================================== my subscriptions

    public Task<CustomerSubscriptions> GetSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default) =>
        WithinBudgetAsync(ReadBudget, cancellationToken, ct => GetSubscriptionsCoreAsync(customer, ct));

    private async Task<CustomerSubscriptions> GetSubscriptionsCoreAsync(BillingCustomer customer, CancellationToken ct)
    {
        var reference = CustomerReference(customer);

        // A read never creates a customer: no Maxio customer means no subscriptions.
        var customerId = await LinkedCustomerIdAsync(reference, ct)
                         ?? await _gateway.FindCustomerIdByReferenceAsync(reference, ct);

        await SettleOpenEnrollmentsAsync(reference, customerId, ct);

        var pending = await _claims.Db.SubscriptionEnrollments.AsNoTracking()
            .Where(e => e.CustomerReference == reference && e.Status != SubscriptionEnrollmentStatus.Active)
            .Select(e => e.ProductHandle)
            .ToListAsync(ct);

        if (customerId is not int id)
        {
            return new CustomerSubscriptions(Array.Empty<SubscriptionDetails>(), pending);
        }

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(id, ct);
        var details = subscriptions
            .Select(MaxioBillingGateway.ToDetails)
            .Where(d => d is not null)
            .Select(d => d!)
            .OrderByDescending(d => d.CreatedAt)
            .ToList();

        return new CustomerSubscriptions(details, pending);
    }

    /// <summary>UNKNOWN OUTCOMES settler: resolves this shopper's Unknown (and stale Pending) enrollments.</summary>
    private async Task SettleOpenEnrollmentsAsync(string reference, int? customerId, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var open = await _claims.Db.SubscriptionEnrollments
            .Where(e => e.CustomerReference == reference && e.Status != SubscriptionEnrollmentStatus.Active)
            .ToListAsync(ct);

        foreach (var enrollment in open)
        {
            if (enrollment.Status == SubscriptionEnrollmentStatus.Pending && now - enrollment.ClaimedAt < StaleClaimAge)
            {
                continue; // a live request owns it
            }

            var (state, subscription) = await SettleEnrollmentAsync(enrollment, customerId, ct);
            if (state == SettleState.Found)
            {
                enrollment.MarkActive(subscription!.Id!.Value);
                await _claims.TrySaveAsync(enrollment, ct);
            }
            else if (state == SettleState.NotFound && now - enrollment.ClaimedAt >= StaleClaimAge)
            {
                // Maxio holds nothing for that reference and nothing can still be sending it: free the plan.
                await _claims.TryReleaseAsync(enrollment, ct);
            }
        }
    }

    private enum SettleState { Found, NotFound, Failed }

    /// <summary>Looks an enrollment's subscription up in Maxio by the reference sent on create.</summary>
    private async Task<(SettleState State, Subscription? Subscription)> SettleEnrollmentAsync(
        SubscriptionEnrollment enrollment, int? customerId, CancellationToken ct)
    {
        try
        {
            var byReference = await _gateway.FindSubscriptionByReferenceAsync(enrollment.EnrollmentReference, ct);
            if (byReference is { Id: not null })
            {
                return (SettleState.Found, byReference);
            }

            if (customerId is int id)
            {
                var since = enrollment.ClaimedAt - ClockSkew;
                var match = (await _gateway.ListCustomerSubscriptionsAsync(id, ct))
                    .Where(s => s.Id is not null)
                    .Where(s => string.Equals(s.Reference, enrollment.EnrollmentReference, StringComparison.Ordinal)
                                || (MaxioBillingGateway.IsLive(s)
                                    && string.Equals(s.Product?.Handle, enrollment.ProductHandle, StringComparison.Ordinal)
                                    && s.CreatedAt >= since))
                    .OrderBy(s => s.CreatedAt)
                    .FirstOrDefault();
                if (match is not null)
                {
                    return (SettleState.Found, match);
                }
            }

            return (SettleState.NotFound, null);
        }
        catch (Exception ex) when (ex is BillingUnavailableException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not settle enrollment {EnrollmentReference}.", enrollment.EnrollmentReference);
            return (SettleState.Failed, null);
        }
    }

    // =================================================================== helpers

    /// <summary>
    /// The Maxio customer reference for a shopper: derived from the authenticated user name (stable across
    /// restarts and the key the Basket/Order flow already uses), never from request input.
    /// </summary>
    internal static string CustomerReference(BillingCustomer customer) =>
        $"eshop:{customer.UserName.Trim().ToLowerInvariant()}";

    /// <summary>Maxio requires first and last name; eShopOnWeb accounts only carry an email.</summary>
    internal static (string FirstName, string LastName) DeriveNames(BillingCustomer customer)
    {
        var source = customer.Email.Contains('@') ? customer.Email : customer.UserName;
        var local = source.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var textInfo = CultureInfo.InvariantCulture.TextInfo;
        string Title(string s) => textInfo.ToTitleCase(s.ToLowerInvariant());

        return parts.Length switch
        {
            0 => ("eShop", "Shopper"),
            1 => (Title(parts[0]), "Shopper"),
            _ => (Title(parts[0]), string.Join(" ", parts.Skip(1).Select(Title))),
        };
    }

    /// <summary>Records a result with its own budget: it must land even if the caller has gone.</summary>
    private async Task RecordAsync<T>(T entity) where T : class
    {
        using var settle = new CancellationTokenSource(SettleBudget);
        if (!await _claims.TrySaveAsync(entity, settle.Token))
        {
            _logger.LogWarning("A billing claim changed underneath this request; the newer state wins.");
        }
    }

    private async Task ReleaseAsync<T>(T claim) where T : class
    {
        try
        {
            using var settle = new CancellationTokenSource(SettleBudget);
            await _claims.TryReleaseAsync(claim, settle.Token);
        }
        catch (Exception ex)
        {
            // A claim we failed to release goes stale and is taken over after StaleClaimAge.
            _logger.LogError(ex, "Failed to release a billing claim.");
        }
    }

    /// <summary>
    /// The one place the total time budget is enforced: every Maxio call in the operation receives the same
    /// linked token, so a hung provider cannot hold the shopper longer than <paramref name="budget"/>.
    /// </summary>
    private static async Task<T> WithinBudgetAsync<T>(TimeSpan budget, CancellationToken callerToken, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException("The billing system did not answer in time.", null, ex);
        }
    }
}
