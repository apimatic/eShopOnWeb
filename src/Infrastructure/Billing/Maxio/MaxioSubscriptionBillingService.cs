using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing.
///
/// Idempotency model (a double-click must never create two customers or two subscriptions):
/// 1. The Maxio customer is keyed by a deterministic reference derived from the eShopOnWeb
///    user; Maxio allows at most one customer per reference. Lookup happens before create,
///    and a lost create race (422 "reference must be unique") resolves by re-looking up.
/// 2. Before enrolling, the customer's existing subscriptions are listed; if a live
///    subscription to the requested plan already exists, it is returned as-is.
/// 3. Subscription creation carries a deterministic uniqueness_token derived from
///    (customer reference, plan handle), so near-simultaneous requests that slip past the
///    guard above are rejected by Maxio's duplicate prevention (409). A 409 is reconciled
///    by re-listing subscriptions; if nothing was created, the operation is retried once
///    with a fresh token.
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>
    /// Prefix for the Maxio customer reference derived from an eShopOnWeb user key.
    /// </summary>
    public const string CustomerReferencePrefix = "eshop-user-";

    /// <summary>
    /// Payment collection method used for signups. The demo plans are configured without
    /// card capture, so subscriptions are created invoice-style instead of auto-charging a
    /// payment method at signup. "invoice" is accepted by both legacy Statements sites and
    /// Relationship Invoicing sites (the latter's native equivalent is "remittance").
    /// </summary>
    private const string InvoicePaymentCollectionMethod = "invoice";

    /// <summary>
    /// Maxio subscription states that end a subscription's life; a subscription in one of
    /// these states does not block enrolling the customer in the same plan again.
    /// </summary>
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended",
    };

    /// <summary>
    /// How many times (and how long) to re-list subscriptions after a 409 duplicate
    /// submission, to let a still-committing racing request become visible.
    /// </summary>
    private const int DuplicateReconciliationAttempts = 3;
    private static readonly TimeSpan DuplicateReconciliationDelay = TimeSpan.FromMilliseconds(250);

    private readonly IMaxioBillingApi _api;
    private readonly MaxioOptions _options;

    public MaxioSubscriptionBillingService(IMaxioBillingApi api, IOptions<MaxioOptions> options)
    {
        _api = api;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureProductFamilyConfigured();

        var products = await _api.ListProductsForFamilyAsync(_options.ProductFamilyHandle!, cancellationToken);

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => new SubscriptionPlan
            {
                Handle = p.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit ?? string.Empty,
            })
            .ToList();
    }

    public async Task<SubscriptionDetails> SubscribeAsync(SubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.UserKey))
        {
            throw new ArgumentException("A user key is required to subscribe.", nameof(request));
        }

        var planHandle = string.IsNullOrWhiteSpace(request.PlanHandle)
            ? SubscriptionRequest.DefaultPlanHandle
            : request.PlanHandle.Trim();

        var customer = await EnsureCustomerAsync(request, cancellationToken);

        // Guard 1: an existing live subscription to this plan is returned, not duplicated.
        var existing = await FindLiveSubscriptionAsync(customer.Id, planHandle, cancellationToken);
        if (existing is not null)
        {
            return Map(existing);
        }

        // Guard 2: a deterministic uniqueness token makes Maxio reject near-simultaneous
        // duplicates of this exact enrollment with 409.
        var uniquenessToken = BuildUniquenessToken(customer.Reference ?? BuildCustomerReference(request.UserKey), planHandle);
        MaxioSubscription created;
        try
        {
            created = await _api.CreateSubscriptionAsync(
                NewSubscriptionRequest(customer.Id, planHandle), uniquenessToken, cancellationToken);
        }
        catch (MaxioDuplicateSubmissionException)
        {
            // The token was already submitted (a racing duplicate request was received by
            // Maxio — note Maxio records a uniqueness token even when the earlier request
            // itself fails or times out). Reconcile by re-listing: if the earlier request
            // created the subscription, return it. The earlier request may still be
            // committing, so poll briefly before concluding nothing was created.
            var raced = await FindLiveSubscriptionWithRetryAsync(customer.Id, planHandle, cancellationToken);
            if (raced is not null)
            {
                return Map(raced);
            }

            // Nothing was created by the earlier submission, so it is safe to retry — with a
            // brand-new token: a derived "retry" suffix would itself collide with any earlier
            // recovery attempt for the same user + plan inside the duplicate-prevention window.
            created = await _api.CreateSubscriptionAsync(
                NewSubscriptionRequest(customer.Id, planHandle), NewUniquenessToken(), cancellationToken);
        }

        return Map(created);
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userKey))
        {
            throw new ArgumentException("A user key is required to list subscriptions.", nameof(userKey));
        }

        var customer = await _api.LookupCustomerByReferenceAsync(BuildCustomerReference(userKey), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _api.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(Map).ToList();
    }

    /// <summary>
    /// Looks the user's Maxio customer up by reference, creating it on first use.
    /// Maxio enforces one customer per reference, so a create that loses a race
    /// (422) is resolved by re-looking up the winner's customer.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionRequest request, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(request.UserKey);

        var existing = await _api.LookupCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = DeriveName(request);

        try
        {
            return await _api.CreateCustomerAsync(new MaxioCustomerCreateRequest
            {
                FirstName = firstName,
                LastName = lastName,
                Email = string.IsNullOrWhiteSpace(request.Email) ? request.UserKey : request.Email,
                Reference = reference,
                Organization = "eShopOnWeb",
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            var raced = await _api.LookupCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private async Task<MaxioSubscription?> FindLiveSubscriptionAsync(int customerId, string planHandle, CancellationToken cancellationToken)
    {
        var subscriptions = await _api.ListCustomerSubscriptionsAsync(customerId, cancellationToken);

        var candidates = subscriptions
            .Where(s => !IsTerminalState(s.State) &&
                        string.Equals(s.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return candidates.FirstOrDefault(s => string.Equals(s.State, "active", StringComparison.OrdinalIgnoreCase))
               ?? candidates.FirstOrDefault();
    }

    /// <summary>
    /// Re-lists the customer's subscriptions after a duplicate-submission (409), giving a
    /// still-committing racing request a brief window to become visible before giving up.
    /// </summary>
    private async Task<MaxioSubscription?> FindLiveSubscriptionWithRetryAsync(int customerId, string planHandle, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var found = await FindLiveSubscriptionAsync(customerId, planHandle, cancellationToken);
            if (found is not null || attempt >= DuplicateReconciliationAttempts)
            {
                return found;
            }

            await Task.Delay(DuplicateReconciliationDelay, cancellationToken);
        }
    }

    private static MaxioSubscriptionCreateRequest NewSubscriptionRequest(int customerId, string planHandle) =>
        new()
        {
            CustomerId = customerId,
            ProductHandle = planHandle,
            PaymentCollectionMethod = InvoicePaymentCollectionMethod,
        };

    private static bool IsTerminalState(string? state) =>
        state is not null && TerminalStates.Contains(state);

    /// <summary>
    /// Deterministic per (customer, plan): identical enrollments produce the same token,
    /// which is what makes Maxio's duplicate-prevention window effective.
    /// </summary>
    private static string BuildUniquenessToken(string customerReference, string planHandle)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{customerReference}:{planHandle}"));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// A fresh, unrelated token for a reconciled retry — see <see cref="SubscribeAsync"/>.
    /// </summary>
    private static string NewUniquenessToken() =>
        Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();

    private static string BuildCustomerReference(string userKey) =>
        $"{CustomerReferencePrefix}{userKey}";

    /// <summary>
    /// Maxio requires first/last name on customers. eShopOnWeb accounts are identified by
    /// their e-mail, so names are derived from the e-mail local part when not supplied.
    /// </summary>
    private static (string FirstName, string LastName) DeriveName(SubscriptionRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.FirstName) && !string.IsNullOrWhiteSpace(request.LastName))
        {
            return (request.FirstName, request.LastName);
        }

        var identity = !string.IsNullOrWhiteSpace(request.Email) ? request.Email : request.UserKey;
        var localPart = identity.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? parts[0] : localPart;
        var lastName = parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "User";

        return (Capitalize(firstName), Capitalize(lastName));
    }

    private static string Capitalize(string value) =>
        string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value.Substring(1);

    private void EnsureProductFamilyConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Subscription billing is not configured: set Maxio:ProductFamilyHandle to the handle of the product family that contains the plans.");
        }
    }

    private static SubscriptionDetails Map(MaxioSubscription subscription) =>
        new()
        {
            Id = subscription.Id,
            State = subscription.State ?? string.Empty,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents,
            Interval = subscription.Product?.Interval ?? 0,
            IntervalUnit = subscription.Product?.IntervalUnit,
            NextBillingAt = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            ExpiresAt = subscription.ExpiresAt,
            CustomerReference = subscription.Customer?.Reference,
        };
}