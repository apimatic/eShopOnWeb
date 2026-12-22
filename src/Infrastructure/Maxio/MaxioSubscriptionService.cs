using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Orchestrates the subscription billing flow against Maxio Advanced Billing.
/// </summary>
/// <remarks>
/// Idempotency design: Maxio is the system of record and no local mapping table is
/// kept. The eShopOnWeb user id is encoded into deterministic Maxio
/// <c>reference</c> values (customers: <c>eshop-cust-{userId}</c>, subscriptions:
/// <c>eshop-sub-{userId}-{productHandle}</c>). Maxio enforces uniqueness of customer
/// references, and every write path first checks for an existing non-terminal
/// subscription. On top of that, the subscribe flow is serialized per user within the
/// process (see <see cref="SubscribeAsync"/>), so repeated or overlapping calls — such as
/// a double-clicked Subscribe button — can never create duplicate customers or
/// subscriptions.
/// </remarks>
public class MaxioSubscriptionService : ISubscriptionBillingService
{
    private const string CustomerReferencePrefix = "eshop-cust-";
    private const string SubscriptionReferencePrefix = "eshop-sub-";

    // Maxio API status codes (spec: 422 Unprocessable Entity on validation/race errors).
    private const int HttpStatusConflict = 409;
    private const int HttpStatusUnprocessableEntity = 422;

    /// <summary>
    /// Maxio subscription states after which a new subscribe attempt should create a
    /// fresh subscription instead of reusing the existing one (spec:
    /// components/schemas/Subscription-State.yaml — end-of-life states).
    /// </summary>
    private static readonly HashSet<string> ReplaceableStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create"
    };

    /// <summary>
    /// Per-user gates that serialize concurrent subscribe calls for the same user within
    /// this process (see <see cref="SubscribeAsync"/>). Keyed by user id; the number of
    /// entries is bounded by the number of registered users. Static so it is shared across
    /// the scoped service instances (one per request).
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserGates = new();

    private readonly IMaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(IMaxioClient client, IOptions<MaxioOptions> options, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();

        // The spec's List Products endpoint has no product-family filter, so the site's
        // products are fetched (paged) and filtered here by family handle.
        var products = await _client.ListProductsAsync(cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null &&
                              string.Equals(product.ProductFamily?.Handle, familyHandle, StringComparison.OrdinalIgnoreCase))
            .Select(MapPlan)
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscriptionResult> SubscribeAsync(SubscriptionSignup signup, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(signup.UserId, nameof(signup.UserId));
        Guard.Against.NullOrWhiteSpace(signup.ProductHandle, nameof(signup.ProductHandle));

        // Serialize the subscribe flow per user. Maxio does not enforce uniqueness of
        // subscription references, so two overlapping requests (e.g. a double-clicked
        // Subscribe button) could otherwise both pass the "already subscribed?" check
        // below and create two subscriptions. This per-user gate makes the second request
        // wait until the first has finished, at which point it finds the existing
        // subscription and returns it. (Customer creation is already race-safe because
        // Maxio enforces customer-reference uniqueness; the gate makes the whole operation
        // atomic per user regardless.)
        // NOTE: this gate is per-process. A multi-instance deployment would additionally
        // need a distributed lock to serialize subscribe calls across instances.
        var gate = UserGates.GetOrAdd(signup.UserId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await SubscribeCoreAsync(signup, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SubscriptionResult> SubscribeCoreAsync(SubscriptionSignup signup, CancellationToken cancellationToken)
    {
        var plans = await GetSubscriptionPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, signup.ProductHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new UnknownSubscriptionPlanException(signup.ProductHandle);
        }

        var customer = await EnsureCustomerAsync(signup, cancellationToken);
        var subscriptionReference = BuildSubscriptionReference(signup.UserId, plan.Handle);

        // 1) Reuse an existing non-terminal subscription for this plan (idempotent replay).
        var existing = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var reusable = existing.FirstOrDefault(s =>
            string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
            !IsReplaceableState(s.State));
        if (reusable is not null)
        {
            _logger.LogInformation(
                "User {UserId} already has subscription {SubscriptionId} ({State}) for plan {PlanHandle}; returning it.",
                signup.UserId, reusable.Id, reusable.State, plan.Handle);
            return new SubscriptionResult(MapSubscription(reusable), Created: false);
        }

        // 2) Race guard: another request may have created the subscription between the
        //    list call above and the create call below.
        var byReference = await _client.LookupSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (byReference is not null && !IsReplaceableState(byReference.State))
        {
            return new SubscriptionResult(MapSubscription(byReference), Created: false);
        }

        // 3) Create the subscription.
        try
        {
            var created = await _client.CreateSubscriptionAsync(new MaxioCreateSubscription
            {
                ProductHandle = plan.Handle,
                CustomerId = customer.Id,
                Reference = subscriptionReference,
                // The eShopOnWeb subscribe flow never collects a card or bank account, so
                // the subscription is created with remittance (invoice) collection — the
                // spec-sanctioned no-card method. Automatic collection is rejected by the
                // site when no payment method is on file (HTTP 422), which would make the
                // hero flow impossible without 3-DS/card capture.
                PaymentCollectionMethod = MaxioCollectionMethods.Remittance
            }, cancellationToken);

            _logger.LogInformation(
                "Created subscription {SubscriptionId} ({State}) for user {UserId} on plan {PlanHandle}.",
                created.Id, created.State, signup.UserId, plan.Handle);
            return new SubscriptionResult(MapSubscription(created), Created: true);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusUnprocessableEntity ||
                                           ex.StatusCode == HttpStatusConflict)
        {
            // Most likely a concurrent duplicate (e.g. reference collision): re-check
            // before surfacing the failure.
            var concurrent = await _client.LookupSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (concurrent is not null && !IsReplaceableState(concurrent.State))
            {
                _logger.LogInformation(
                    "Concurrent subscription {SubscriptionId} for user {UserId} found after a failed create; returning it.",
                    concurrent.Id, signup.UserId);
                return new SubscriptionResult(MapSubscription(concurrent), Created: false);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userId, nameof(userId));

        var customer = await _client.LookupCustomerByReferenceAsync(BuildCustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<Subscription>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Select(MapSubscription)
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTime.MinValue)
            .ToList();
    }

    /// <summary>
    /// Looks the user's Maxio customer up by reference and creates it when missing.
    /// Maxio enforces reference uniqueness, so a create failure caused by a concurrent
    /// request is resolved by looking the customer up again.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionSignup signup, CancellationToken cancellationToken)
    {
        var customerReference = BuildCustomerReference(signup.UserId);

        var existing = await _client.LookupCustomerByReferenceAsync(customerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = ResolveCustomerName(signup);

        try
        {
            var created = await _client.CreateCustomerAsync(new MaxioCreateCustomer
            {
                FirstName = firstName,
                LastName = lastName,
                Email = signup.Email,
                Reference = customerReference
            }, cancellationToken);

            _logger.LogInformation("Created Maxio customer {CustomerId} for user {UserId}.", created.Id, signup.UserId);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusUnprocessableEntity)
        {
            // Another request won the race and created the customer first.
            var concurrent = await _client.LookupCustomerByReferenceAsync(customerReference, cancellationToken);
            if (concurrent is not null)
            {
                return concurrent;
            }

            throw;
        }
    }

    private static string BuildCustomerReference(string userId) => $"{CustomerReferencePrefix}{userId}";

    private static string BuildSubscriptionReference(string userId, string productHandle) =>
        $"{SubscriptionReferencePrefix}{userId}-{productHandle}";

    private static bool IsReplaceableState(string? state) =>
        state is not null && ReplaceableStates.Contains(state);

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "The Maxio integration is not configured. Set 'Maxio:ProductFamilyHandle' " +
                "(environment fallback: MAXIO_DEFAULT_PRODUCT_FAMILY) to the handle of the " +
                "product family that contains the subscription plans.");
        }

        return _options.ProductFamilyHandle!;
    }

    /// <summary>
    /// Maxio requires first name, last name and email on a customer. eShopOnWeb accounts
    /// only carry a user name/e-mail, so names are derived deterministically: an
    /// explicit override wins; otherwise the e-mail local part (or user name) is split
    /// on '.', '_', '-' or whitespace.
    /// </summary>
    private static (string FirstName, string LastName) ResolveCustomerName(SubscriptionSignup signup)
    {
        if (!string.IsNullOrWhiteSpace(signup.FirstName) && !string.IsNullOrWhiteSpace(signup.LastName))
        {
            return (signup.FirstName!, signup.LastName!);
        }

        var source = !string.IsNullOrWhiteSpace(signup.UserName) ? signup.UserName : signup.Email;
        var localPart = source.Contains('@') ? source.Split('@')[0] : source;

        var parts = localPart
            .Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(Capitalize)
            .Where(part => part.Length > 0)
            .ToList();

        var firstName = signup.FirstName is { Length: > 0 } ? signup.FirstName! : (parts.Count > 0 ? parts[0] : "Customer");
        var lastName = signup.LastName is { Length: > 0 }
            ? signup.LastName!
            : (parts.Count > 1 ? string.Join(" ", parts[1..]) : firstName);

        return (firstName, lastName);
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];

    private static SubscriptionPlan MapPlan(MaxioProduct product) => new(
        Id: product.Id,
        Handle: product.Handle ?? string.Empty,
        Name: product.Name ?? product.Handle ?? string.Empty,
        Description: product.Description,
        PriceInCents: product.PriceInCents,
        Interval: product.Interval,
        IntervalUnit: product.IntervalUnit,
        Taxable: product.Taxable);

    private static Subscription MapSubscription(MaxioSubscription subscription) => new(
        Id: subscription.Id,
        Reference: subscription.Reference,
        State: subscription.State ?? string.Empty,
        PlanHandle: subscription.Product?.Handle,
        PlanName: subscription.Product?.Name,
        PriceInCents: subscription.Product?.PriceInCents ?? subscription.ProductPriceInCents,
        Interval: subscription.Product?.Interval ?? 0,
        IntervalUnit: subscription.Product?.IntervalUnit,
        ActivatedAt: subscription.ActivatedAt,
        CurrentPeriodStartedAt: subscription.CurrentPeriodStartedAt,
        // current_period_ends_at is when the next regularly scheduled charge occurs.
        NextBillingAt: subscription.CurrentPeriodEndsAt,
        CreatedAt: subscription.CreatedAt,
        ExpiresAt: subscription.ExpiresAt,
        CanceledAt: subscription.CanceledAt);
}