using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sdk = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscription billing on top of Maxio Advanced Billing (system of record).
/// Writes follow: claim in the app's own store -> Maxio call -> record the result.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200; // Maxio's documented per_page maximum

    // The SDK never resends our POSTs on 5xx/transport failures; this also stops the 408/425/429/503 resend,
    // so at most one write reaches Maxio per call. Ambiguity is settled by re-reading (see Settle*).
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<SubscriptionPlanListing> ListPlansAsync(CancellationToken ct = default)
    {
        var plans = new List<SubscriptionPlan>();
        var complete = false;
        try
        {
            for (var page = 1; page <= _settings.MaxPlanPages; page++)
            {
                var pageNo = page;
                var items = await Bounded(_settings.ReadBudgetSeconds, ct, t =>
                    _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                            Page = pageNo,
                            PerPage = PlanPageSize,
                        },
                        cancellationToken: t));

                foreach (var item in items)
                {
                    var p = item.Product;
                    if (p.ArchivedAt is not null || string.IsNullOrEmpty(p.Handle)) continue;
                    var cents = p.PriceInCents ?? 0;
                    plans.Add(new SubscriptionPlan(
                        p.Handle, p.Name ?? p.Handle, p.Description, cents / 100m, cents,
                        p.Interval, p.IntervalUnit?.Value));
                }

                if (items.Count < PlanPageSize) { complete = true; break; }
            }
        }
        catch (Exception ex) when (IsProviderFailure(ex, ct))
        {
            throw TranslateRead(ex, "list plans");
        }

        if (!complete)
            _logger.LogWarning("Plan listing stopped at the {Cap}-page cap; reporting it as incomplete.", _settings.MaxPlanPages);
        return new SubscriptionPlanListing(plans, complete);
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscribeResult> SubscribeAsync(SubscriberIdentity subscriber, string planHandle, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionPlanNotFoundException(planHandle ?? string.Empty);

        // Invariant: only a plan from the listing (configured family, not archived) may be subscribed to.
        var listing = await ListPlansAsync(ct);
        var plan = listing.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw listing.IsComplete
                ? new SubscriptionPlanNotFoundException(planHandle)
                : new SubscriptionCatalogIncompleteException();
        }

        var customerId = await EnsureCustomerAsync(subscriber, ct);

        var claim = new SubscriptionClaim
        {
            UserId = subscriber.UserId,
            PlanHandle = plan.Handle,
            Reference = SubscriptionClaim.BuildReference(subscriber.UserId, plan.Handle),
            Status = ClaimStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        // Claim first (primary key refuses a second claim), then call Maxio.
        if (!await TryClaimAsync(claim, new object[] { claim.UserId, claim.PlanHandle }, ct))
        {
            var existing = await _db.SubscriptionClaims.SingleAsync(
                c => c.UserId == subscriber.UserId && c.PlanHandle == plan.Handle, ct);

            if (existing.Status == ClaimStatus.Completed && existing.MaxioSubscriptionId is int existingId)
            {
                var current = await ReadSubscriptionAsync(existingId, ct)
                              ?? throw new BillingProviderUnavailableException("The existing subscription could not be read from the billing provider.");
                return new SubscribeResult(Summarize(current, plan.Handle, plan.Name), true);
            }

            // Pending: a previous attempt may have reached Maxio. Settle by reference.
            var found = await FindSubscriptionAsync(existing.Reference, ct);
            if (found is not null)
            {
                await CompleteAsync(existing, found.Id);
                return new SubscribeResult(Summarize(found, plan.Handle, plan.Name), true);
            }

            if (DateTimeOffset.UtcNow - existing.CreatedAt < TimeSpan.FromSeconds(_settings.StaleClaimSeconds))
                throw new SubscriptionInProgressException();

            // Abandoned claim and nothing at Maxio: retake it.
            existing.CreatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            claim = existing;
        }

        return await CreateSubscriptionAsync(claim, plan, customerId, ct);
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(SubscriptionClaim claim, SubscriptionPlan plan, int customerId, CancellationToken ct)
    {
        Sdk.Subscription? created = null;
        try
        {
            var response = await Bounded(_settings.WriteBudgetSeconds, ct, t =>
                _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new Sdk.CreateSubscriptionRequest
                        {
                            Subscription = new Sdk.CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                Reference = claim.Reference,
                                PaymentCollectionMethod = CollectionMethodOrNull(),
                            },
                        },
                    },
                    requestOptions: NoRetry,
                    cancellationToken: t));
            created = response.Subscription;
            if (created?.Id is null)
                throw new InvalidOperationException("Maxio returned a subscription response without a subscription id.");
        }
        catch (Exception ex) when (IsProviderFailure(ex, ct) || ex is InvalidOperationException)
        {
            var kind = ex is InvalidOperationException ? Failure.Ambiguous : Classify(ex, ct);

            // Whatever the failure, Maxio may hold a subscription for our reference (lost response, or a
            // refusal that still left a record): settle by re-reading before releasing the claim.
            if (kind == Failure.Ambiguous)
                _logger.LogWarning(ex, "CreateSubscription outcome unknown for {Reference}; re-reading.", claim.Reference);
            Sdk.Subscription? found = null;
            try { found = await FindSubscriptionAsync(claim.Reference, ct); }
            catch (SubscriptionException) when (kind == Failure.Ambiguous)
            {
                throw new SubscriptionOutcomeUnknownException(ex); // inconclusive: claim stays Pending
            }
            catch (SubscriptionException) { /* refusal already known; fall through to release */ }

            var usable = found is not null && found.State != Sdk.Enums.SubscriptionState.FailedToCreate;
            if (!usable)
            {
                await ReleaseAsync(claim); // confirmed not created
                if (kind == Failure.Ambiguous)
                    throw new BillingProviderUnavailableException("The billing provider did not accept the subscription request; please retry.", ex);
                throw TranslateWrite(ex, kind, "create subscription", _logger);
            }

            created = found;
        }

        await CompleteAsync(claim, created!.Id);
        _logger.LogInformation("Subscribed user {UserId} to {Plan}: Maxio subscription {SubscriptionId}.",
            claim.UserId, plan.Handle, created.Id);
        return new SubscribeResult(Summarize(created, plan.Handle, plan.Name), false);
    }

    // ------------------------------------------------------------- customer

    private async Task<int> EnsureCustomerAsync(SubscriberIdentity who, CancellationToken ct)
    {
        var link = new MaxioCustomerLink { UserId = who.UserId, Status = ClaimStatus.Pending, CreatedAt = DateTimeOffset.UtcNow };

        // Claim first (primary key UserId), then call Maxio.
        if (await TryClaimAsync(link, new object[] { who.UserId }, ct))
            return await CreateOrLinkCustomerAsync(link, who, ct);

        var existing = await _db.MaxioCustomerLinks.SingleAsync(l => l.UserId == who.UserId, ct);
        if (existing.Status == ClaimStatus.Completed && existing.MaxioCustomerId is int id)
            return id;

        // Pending: settle by reference.
        var found = await FindCustomerAsync(who.UserId, ct);
        if (found?.Id is int foundId)
        {
            await CompleteCustomerAsync(existing, foundId);
            return foundId;
        }

        if (DateTimeOffset.UtcNow - existing.CreatedAt < TimeSpan.FromSeconds(_settings.StaleClaimSeconds))
            throw new SubscriptionInProgressException();

        existing.CreatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return await CreateOrLinkCustomerAsync(existing, who, ct);
    }

    private async Task<int> CreateOrLinkCustomerAsync(MaxioCustomerLink link, SubscriberIdentity who, CancellationToken ct)
    {
        try
        {
            var existing = await FindCustomerAsync(who.UserId, ct);
            if (existing?.Id is int existingId)
            {
                await CompleteCustomerAsync(link, existingId);
                return existingId;
            }

            var response = await Bounded(_settings.WriteBudgetSeconds, ct, t =>
                _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new Sdk.CreateCustomerRequest
                        {
                            Customer = new Sdk.CreateCustomer
                            {
                                FirstName = who.UserName,
                                LastName = "eShopOnWeb",
                                Email = who.Email,
                                Reference = who.UserId, // Maxio refuses a duplicate reference
                            },
                        },
                    },
                    requestOptions: NoRetry,
                    cancellationToken: t));

            var id = response.Customer.Id
                     ?? throw new InvalidOperationException("Maxio returned a customer without an id.");
            await CompleteCustomerAsync(link, id);
            _logger.LogInformation("Created Maxio customer {CustomerId} for user {UserId}.", id, who.UserId);
            return id;
        }
        catch (Exception ex) when (IsProviderFailure(ex, ct) || ex is InvalidOperationException)
        {
            var kind = ex is InvalidOperationException ? Failure.Ambiguous : Classify(ex, ct);

            // Whatever happened, the customer may exist (duplicate-reference refusal, lost response): re-read.
            Sdk.Customer? found = null;
            try { found = await FindCustomerAsync(who.UserId, ct); }
            catch (SubscriptionException) { /* inconclusive */ }

            if (found?.Id is int foundId)
            {
                await CompleteCustomerAsync(link, foundId);
                return foundId;
            }

            if (kind == Failure.Ambiguous)
            {
                _logger.LogWarning(ex, "CreateCustomer outcome unknown for user {UserId}; claim kept Pending.", who.UserId);
                throw new SubscriptionOutcomeUnknownException(ex);
            }

            await ReleaseAsync(link);
            throw TranslateWrite(ex, kind, "create customer", _logger);
        }
    }

    // ------------------------------------------------------- my subscriptions

    public async Task<IReadOnlyList<SubscriptionSummary>> ListSubscriptionsAsync(SubscriberIdentity subscriber, CancellationToken ct = default)
    {
        var claims = await _db.SubscriptionClaims
            .Where(c => c.UserId == subscriber.UserId)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync(ct);

        var result = new List<SubscriptionSummary>();
        foreach (var claim in claims)
        {
            Sdk.Subscription? sub;
            if (claim.Status == ClaimStatus.Completed && claim.MaxioSubscriptionId is int id)
            {
                sub = await ReadSubscriptionAsync(id, ct);
            }
            else
            {
                // Pending: settle by reference (an unknown outcome from an earlier request).
                sub = await FindSubscriptionAsync(claim.Reference, ct);
                if (sub is not null)
                {
                    await CompleteAsync(claim, sub.Id);
                }
                else if (DateTimeOffset.UtcNow - claim.CreatedAt >= TimeSpan.FromSeconds(_settings.StaleClaimSeconds))
                {
                    await ReleaseAsync(claim); // never reached Maxio
                }
            }

            if (sub is not null)
                result.Add(Summarize(sub, claim.PlanHandle, null));
        }

        return result;
    }

    // -------------------------------------------------------- provider reads

    private async Task<Sdk.Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Bounded(_settings.ReadBudgetSeconds, ct, t =>
                _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t));
            return r.Customer;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (IsProviderFailure(ex, ct))
        {
            throw TranslateRead(ex, "look up customer");
        }
    }

    private async Task<Sdk.Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Bounded(_settings.ReadBudgetSeconds, ct, t =>
                _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference }, cancellationToken: t));
            return r.Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (IsProviderFailure(ex, ct))
        {
            throw TranslateRead(ex, "find subscription");
        }
    }

    private async Task<Sdk.Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await Bounded(_settings.ReadBudgetSeconds, ct, t =>
                _client.Subscriptions.ReadSubscription(
                    new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t));
            return r.Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (IsProviderFailure(ex, ct))
        {
            throw TranslateRead(ex, "read subscription");
        }
    }

    // ---------------------------------------------------------------- store

    /// <summary>
    /// Inserts the claim. Returns false when the store refuses it because the key is already claimed.
    /// Any other failure (store down, ...) is rethrown.
    /// </summary>
    private async Task<bool> TryClaimAsync<T>(T claim, object[] key, CancellationToken ct) where T : class
    {
        _db.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.Set<T>().FindAsync(key, ct) is not null)
                return false; // the store refused a duplicate claim
            throw;
        }
    }

    private async Task CompleteAsync(SubscriptionClaim claim, int? maxioId)
    {
        claim.MaxioSubscriptionId = maxioId;
        claim.Status = ClaimStatus.Completed;
        await SaveQuietlyAsync("record subscription id");
    }

    private async Task CompleteCustomerAsync(MaxioCustomerLink link, int maxioId)
    {
        link.MaxioCustomerId = maxioId;
        link.Status = ClaimStatus.Completed;
        await SaveQuietlyAsync("record customer id");
    }

    /// <summary>Recording is best-effort once Maxio has acted: a later call settles Pending claims by reference.</summary>
    private async Task SaveQuietlyAsync(string what)
    {
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (Exception ex) { _logger.LogError(ex, "Could not {What}; the claim stays Pending and will be settled by reference.", what); }
    }

    private async Task ReleaseAsync(object claim)
    {
        try
        {
            _db.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release a claim after the provider refused the call.");
        }
    }

    // -------------------------------------------------------------- helpers

    private static async Task<T> Bounded<T>(int seconds, CancellationToken ct, Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return await call(cts.Token).ConfigureAwait(false);
    }

    private Sdk.Enums.CollectionMethod? CollectionMethodOrNull() =>
        !string.IsNullOrWhiteSpace(_settings.PaymentCollectionMethod)
        && Sdk.Enums.CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var m)
            ? m
            : null;

    private enum Failure { Ambiguous, Rejected, Unavailable }

    private static bool IsProviderFailure(Exception ex, CancellationToken ct) =>
        ex is SdkException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private static Failure Classify(Exception ex, CancellationToken ct)
    {
        switch (ex)
        {
            case AuthSchemeException:
                return Failure.Unavailable;
            case ResponseDeserializationException r when (int)r.StatusCode is >= 200 and < 300:
                return Failure.Ambiguous;
            case ApiException a:
                var s = (int)a.StatusCode;
                if (s is 401 or 403 or 408 or 425 or 429 or 503) return Failure.Unavailable; // not processed / our fault
                return s >= 500 ? Failure.Ambiguous : Failure.Rejected;
            default: // SdkConnectionException, SdkTimeoutException, budget cancellation
                return Failure.Ambiguous;
        }
    }

    private SubscriptionException TranslateRead(Exception ex, string what)
    {
        LogProviderFailure(_logger, ex, what);
        return new BillingProviderUnavailableException($"The billing provider could not {what}.", ex);
    }

    private static SubscriptionException TranslateWrite(Exception ex, Failure kind, string what, ILogger logger)
    {
        LogProviderFailure(logger, ex, what);
        if (kind == Failure.Rejected)
        {
            var detail = ex is ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> sub
                         && sub.Error.TryGetErrorListResponse1(out var list)
                ? string.Join("; ", list.Errors)
                : "the request was rejected";
            return new SubscriptionRejectedException($"The billing provider rejected the request to {what}: {detail}.", ex);
        }

        return new BillingProviderUnavailableException($"The billing provider could not {what}; please retry.", ex);
    }

    private static void LogProviderFailure(ILogger logger, Exception ex, string what)
    {
        if (ex is ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> sub
            && sub.Error.TryGetErrorListResponse1(out var errors))
            logger.LogWarning("Maxio call to {What} failed: HTTP {Status}: {Errors}", what, (int)sub.StatusCode, string.Join("; ", errors.Errors));
        else if (ex is ApiException api)
            logger.LogWarning(ex, "Maxio call to {What} failed: HTTP {Status} ({Method} {Uri}).", what, (int)api.StatusCode, api.Method, api.RequestUri);
        else
            logger.LogWarning(ex, "Maxio call to {What} failed: {Type}.", what, ex.GetType().Name);
    }

    private static SubscriptionSummary Summarize(Sdk.Subscription s, string planHandle, string? planName)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0;
        return new SubscriptionSummary(
            s.Id ?? 0,
            s.Product?.Handle ?? planHandle,
            s.Product?.Name ?? planName ?? planHandle,
            cents / 100m,
            cents,
            s.State?.Value,
            s.NextAssessmentAt,
            s.CurrentPeriodEndsAt);
    }
}
