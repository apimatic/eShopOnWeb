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
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SdkCustomer = MaxioAdvancedBilling.Models.Customer;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing implementation of <see cref="ISubscriptionBillingService"/>.
/// Maxio is the system of record: nothing is persisted locally. The Maxio customer for a shopper is
/// found by the reference <c>eshop-{userId}</c>; ownership of a subscription is that reference on its customer.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const string CustomerReferencePrefix = "eshop-";
    private const int PageSize = 200;
    private const int MaxPages = 20;
    private const int LockStripes = 64;

    // Total budget of one call (enforced by a CancellationToken; the SDK's Timeout is per attempt).
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    // Every write goes out exactly once: the SDK would otherwise resend a POST on a 503.
    private static readonly RequestOptions SingleAttempt = new() { MaxRetries = 0 };

    // Fixed striped locks: memory stays flat however many shoppers come.
    private readonly SemaphoreSlim[] _locks =
        Enumerable.Range(0, LockStripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _familyId;
    private readonly CollectionMethod _collectionMethod;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _familyId = "handle:" + options.Value.ProductFamilyHandle;
        _collectionMethod = CollectionMethod.TryGetKnownValue(options.Value.PaymentCollectionMethod, out var method) && method is not null
            ? method
            : throw new InvalidOperationException("Maxio:PaymentCollectionMethod is not a known collection method.");
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var cts = Budget(cancellationToken);
        return await Guard(() => ReadPlansAsync(cts.Token), cancellationToken);
    }

    private async Task<SubscriptionPlanCatalog> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = _familyId, Page = page, PerPage = PageSize },
                cancellationToken: ct);

            foreach (var item in products)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new SubscriptionPlan(p.Handle, p.Name, p.Description, p.PriceInCents, p.Interval, p.IntervalUnit?.ToString()));
            }

            if (products.Count < PageSize) break;
            if (page >= MaxPages) { truncated = true; break; }
        }
        return new SubscriptionPlanCatalog(plans, truncated);
    }

    private async Task EnsurePlanOfferedAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionBillingException(SubscriptionFailureKind.InvalidRequest, "planHandle is required.");
        var catalog = await ReadPlansAsync(ct);
        if (!catalog.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            throw new SubscriptionBillingException(SubscriptionFailureKind.InvalidRequest,
                $"'{planHandle}' is not a subscription plan that is offered.");
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscribeResult> SubscribeAsync(SubscriberIdentity subscriber, string planHandle, CancellationToken cancellationToken)
    {
        var reference = ReferenceFor(subscriber);
        // A write runs on the call budget alone: a caller hanging up must not cut it after Maxio may have acted.
        using var cts = Budget(CancellationToken.None);
        var ct = cts.Token;
        return await Guard(async () =>
        {
            await EnsurePlanOfferedAsync(planHandle, ct);
            using var _ = await LockAsync(reference, ct);

            var customer = await FindCustomerAsync(reference, ct) ?? await CreateCustomerAsync(subscriber, reference, ct);

            var held = await FindHeldAsync(customer.Id!.Value, planHandle, ct);
            if (held is not null)
                return new SubscribeResult(held, false);

            try
            {
                var created = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerReference = reference,
                                PaymentCollectionMethod = _collectionMethod,
                            }
                        }
                    },
                    SingleAttempt, ct);

                var sub = created.Subscription
                    ?? throw new SubscriptionBillingException(SubscriptionFailureKind.Unavailable, "The billing system returned an unreadable response.");
                var summary = ToSummary(sub);
                if (summary.State is null || summary.PlanHandle is null || summary.NextBillingAt is null)
                    summary = await ReadOwnedAsync(reference, sub.Id!.Value, ct, ownershipRequired: false) is { } reread ? ToSummary(reread) : summary;

                _logger.LogInformation("Subscribed {Reference} to {Plan}: subscription {SubscriptionId} ({State})",
                    reference, planHandle, summary.SubscriptionId, summary.State);
                return new SubscribeResult(summary, true);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                throw Rejected(ex, ex.Error.TryGetErrorListResponseModel(out var list) ? list.Errors : null);
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                // The write may have landed: what the shopper holds now is the truth.
                var reconciled = await FindHeldAsync(customer.Id!.Value, planHandle, ct);
                if (reconciled is not null)
                    return new SubscribeResult(reconciled, true);
                throw;
            }
        }, CancellationToken.None);
    }

    private async Task<SdkCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var customer = response.Customer;
            return customer?.Id is null ? null : customer;
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException && ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // a genuine "no such customer" — never a parse failure
        }
    }

    private async Task<SdkCustomer> CreateCustomerAsync(SubscriberIdentity subscriber, string reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subscriber.Email))
            throw new SubscriptionBillingException(SubscriptionFailureKind.Rejected, "The account profile is incomplete: an e-mail address is required to subscribe.");

        var local = subscriber.Email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "(eShopOnWeb)",
                            Email = subscriber.Email,
                            Reference = reference,
                        }
                    }
                },
                SingleAttempt, ct);
            return created.Customer is { Id: not null } c ? c
                : throw new SubscriptionBillingException(SubscriptionFailureKind.Unavailable, "The billing system returned an unreadable response.");
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            // Reference already taken by a concurrent request (other instance)? Find it again.
            var existing = await FindCustomerAsync(reference, ct);
            if (existing is not null) return existing;
            throw Rejected(ex, null);
        }
        catch (Exception ex) when (IsAmbiguous(ex))
        {
            var existing = await FindCustomerAsync(reference, ct);
            if (existing is not null) return existing;
            throw;
        }
    }

    private async Task<SubscriptionSummary?> FindHeldAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return subs
            .Select(s => s.Subscription)
            .Where(s => s is not null && IsHeld(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal))
            .Select(s => ToSummary(s!))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();
    }

    // ----------------------------------------------------------------- list

    public async Task<IReadOnlyList<SubscriptionSummary>> ListSubscriptionsAsync(SubscriberIdentity subscriber, CancellationToken cancellationToken)
    {
        var reference = ReferenceFor(subscriber);
        using var cts = Budget(cancellationToken);
        return await Guard<IReadOnlyList<SubscriptionSummary>>(async () =>
        {
            var customer = await FindCustomerAsync(reference, cts.Token);
            if (customer is null) return Array.Empty<SubscriptionSummary>();
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: cts.Token);
            return subs.Where(s => s.Subscription is not null)
                .Select(s => ToSummary(s.Subscription!))
                .OrderByDescending(s => s.CreatedAt)
                .ToList();
        }, cancellationToken);
    }

    // --------------------------------------------------------------- switch

    public async Task<SubscriptionSummary> SwitchPlanAsync(SubscriberIdentity subscriber, int subscriptionId, string planHandle, CancellationToken cancellationToken)
    {
        var reference = ReferenceFor(subscriber);
        using var cts = Budget(CancellationToken.None);
        var ct = cts.Token;
        return await Guard(async () =>
        {
            await EnsurePlanOfferedAsync(planHandle, ct);
            using var _ = await LockAsync(reference, ct);

            var current = await ReadOwnedAsync(reference, subscriptionId, ct);
            if (!IsSwitchable(current))
                throw new SubscriptionBillingException(SubscriptionFailureKind.Conflict,
                    $"A subscription in state '{current.State}' cannot change plan.");
            if (string.Equals(current.Product?.Handle, planHandle, StringComparison.Ordinal))
                return ToSummary(current);

            try
            {
                var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    },
                    SingleAttempt, ct);
                var sub = migrated.Subscription
                    ?? throw new SubscriptionBillingException(SubscriptionFailureKind.Unavailable, "The billing system returned an unreadable response.");
                _logger.LogInformation("Subscription {SubscriptionId} of {Reference} moved to {Plan}", subscriptionId, reference, planHandle);
                return ToSummary(sub);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex)
            {
                throw Rejected(ex, ex.Error.TryGetErrorListResponseModel(out var list) ? list.Errors : null);
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                var now = await ReadOwnedAsync(reference, subscriptionId, ct);
                if (string.Equals(now.Product?.Handle, planHandle, StringComparison.Ordinal))
                    return ToSummary(now);
                throw;
            }
        }, CancellationToken.None);
    }

    // --------------------------------------------------------------- cancel

    public async Task<SubscriptionSummary> CancelAsync(SubscriberIdentity subscriber, int subscriptionId, CancellationToken cancellationToken)
    {
        var reference = ReferenceFor(subscriber);
        using var cts = Budget(CancellationToken.None);
        var ct = cts.Token;
        return await Guard(async () =>
        {
            using var _ = await LockAsync(reference, ct);

            var current = await ReadOwnedAsync(reference, subscriptionId, ct);
            if (current.State == SubscriptionState.Canceled)
                return ToSummary(current);

            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SingleAttempt, ct);
                var sub = canceled.Subscription
                    ?? throw new SubscriptionBillingException(SubscriptionFailureKind.Unavailable, "The billing system returned an unreadable response.");
                _logger.LogInformation("Subscription {SubscriptionId} of {Reference} canceled", subscriptionId, reference);
                return ToSummary(sub);
            }
            catch (ApiException<CancelSubscriptionError> ex)
            {
                // "already canceled" or any refusal: what the shopper holds now decides.
                var now = await ReadOwnedAsync(reference, subscriptionId, ct);
                if (now.State == SubscriptionState.Canceled) return ToSummary(now);
                string[]? errors = null;
                if (ex.Error.TryGetCancelSubscriptionErrorResponse(out var resp))
                {
                    if (resp.TryGetErrorListResponseModel(out var list)) errors = list.Errors.ToArray();
                    else if (resp.TryGetSingleErrorResponseModel(out var single)) errors = [single.Error];
                }
                throw Rejected(ex, errors);
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                var now = await ReadOwnedAsync(reference, subscriptionId, ct);
                if (now.State == SubscriptionState.Canceled) return ToSummary(now);
                throw;
            }
        }, CancellationToken.None);
    }

    // -------------------------------------------------------------- helpers

    /// <summary>Reads a subscription; 404 unless it belongs to the shopper (never reveal existence).</summary>
    private async Task<Subscription> ReadOwnedAsync(string reference, int subscriptionId, CancellationToken ct, bool ownershipRequired = true)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            var sub = response.Subscription
                ?? throw new SubscriptionBillingException(SubscriptionFailureKind.Unavailable, "The billing system returned an unreadable response.");
            if (ownershipRequired && !string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
                throw NotFound();
            return sub;
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException && ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw NotFound();
        }
    }

    private static SubscriptionBillingException NotFound() =>
        new(SubscriptionFailureKind.NotFound, "Subscription not found.");

    private static bool IsHeld(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired &&
        s.State != SubscriptionState.FailedToCreate && s.State != SubscriptionState.TrialEnded &&
        s.State != SubscriptionState.Unpaid;

    private static bool IsSwitchable(Subscription s) =>
        s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static SubscriptionSummary ToSummary(Subscription s) =>
        new(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.Product?.PriceInCents,
            s.State?.ToString(), s.NextAssessmentAt, s.CanceledAt, s.CreatedAt);

    private static string ReferenceFor(SubscriberIdentity subscriber) => CustomerReferencePrefix + subscriber.UserId;

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private async Task<IDisposable> LockAsync(string key, CancellationToken ct)
    {
        var gate = _locks[(int)((uint)StringComparer.Ordinal.GetHashCode(key) % LockStripes)];
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>A write whose outcome is unknown: transport failure or unreadable 2xx body.</summary>
    private static bool IsAmbiguous(Exception ex) =>
        ex is SdkConnectionException ||
        (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300) ||
        (ex is ApiException api and not ResponseDeserializationException && (int)api.StatusCode >= 500);

    private SubscriptionBillingException Rejected(ApiException ex, IEnumerable<string>? errors)
    {
        _logger.LogWarning("Billing system refused a request with HTTP {Status}", (int)ex.StatusCode);
        var detail = errors is null ? null : string.Join(" ", errors.Where(e => !string.IsNullOrWhiteSpace(e)));
        var kind = (int)ex.StatusCode >= 500 ? SubscriptionFailureKind.Unavailable : SubscriptionFailureKind.Rejected;
        var message = kind == SubscriptionFailureKind.Unavailable
            ? "The billing system is unavailable."
            : string.IsNullOrWhiteSpace(detail) ? "The billing system rejected the request." : detail;
        return new SubscriptionBillingException(kind, message, ex);
    }

    /// <summary>The one boundary where SDK failures become <see cref="SubscriptionBillingException"/>.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call, CancellationToken caller)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionBillingException) { throw; }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex)
        {
            _logger.LogError(ex, "Billing call exceeded its budget");
            throw new SubscriptionBillingException(SubscriptionFailureKind.TimedOut, "The billing system did not answer in time.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Billing system timed out");
            throw new SubscriptionBillingException(SubscriptionFailureKind.TimedOut, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Billing system unreachable");
            throw new SubscriptionBillingException(SubscriptionFailureKind.TimedOut, "The billing system could not be reached.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Billing system returned an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            throw new SubscriptionBillingException(SubscriptionFailureKind.Unavailable, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            _logger.LogError(ex, "Billing system answered HTTP {Status}", (int)ex.StatusCode);
            throw new SubscriptionBillingException(SubscriptionFailureKind.Unavailable, "The billing system could not complete the request.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing credentials are missing or were not accepted");
            throw new SubscriptionBillingException(SubscriptionFailureKind.Unavailable, "The billing system is not available.", ex);
        }
    }
}
