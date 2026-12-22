using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Orchestrates subscription billing against Maxio Advanced Billing, with Maxio as the
/// system of record (no local persistence of the user ↔ subscription mapping is needed:
/// the Maxio customer <c>reference</c> carries the eShopOnWeb account identifier).
/// </summary>
public class SubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>
    /// Maxio subscription states that are end-of-life per the Maxio OpenAPI specification.
    /// A subscription in any other state — including problem states such as past_due and
    /// on_hold, which Maxio documents as resumable — counts as an existing enrollment and
    /// blocks creating a second subscription to the same plan, so a double-click (or a
    /// retry) can never double-enroll a user.
    /// </summary>
    private static readonly HashSet<string> EndOfLifeStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly IMaxioBillingClient _client;
    private readonly ISubscriberResolver _subscriberResolver;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        IMaxioBillingClient client,
        ISubscriberResolver subscriberResolver,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _subscriberResolver = subscriberResolver;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();

        var products = await _client.ListProductsForFamilyAsync(FamilyPathSegment(familyHandle), cancellationToken).ConfigureAwait(false);

        return products
            .Where(product => product.ArchivedAt is null)
            .Select(MapPlan)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userReference, CancellationToken cancellationToken = default)
    {
        RequireUserReference(userReference);

        var customer = await _client.FindCustomerByReferenceAsync(userReference, cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            // The user has never subscribed: no Maxio customer exists. This is a read
            // operation, so it does not create one.
            return Array.Empty<SubscriptionInfo>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        return subscriptions.Select(MapSubscription).ToList();
    }

    /// <inheritdoc />
    public async Task<SubscriptionResult> SubscribeAsync(string userReference, string productHandle, CancellationToken cancellationToken = default)
    {
        RequireUserReference(userReference);

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A product handle is required to subscribe.", nameof(productHandle));
        }

        var familyHandle = RequireProductFamilyHandle();

        // Validate the plan against the configured product family before creating anything,
        // so an unknown handle fails with a clean 404 instead of an upstream 422 — and so a
        // caller can never enroll a user in a plan outside the configured family.
        var plans = await _client.ListProductsForFamilyAsync(FamilyPathSegment(familyHandle), cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(p =>
            string.Equals(p.Handle, productHandle, StringComparison.OrdinalIgnoreCase) && p.ArchivedAt is null);

        if (plan is null)
        {
            throw new MaxioBillingException(
                $"Plan '{productHandle}' was not found in product family '{familyHandle}'.",
                statusCode: 404);
        }

        var subscriber = await _subscriberResolver.ResolveAsync(userReference, cancellationToken).ConfigureAwait(false);
        var customer = await EnsureCustomerAsync(subscriber, cancellationToken).ConfigureAwait(false);

        var existing = (await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(s => IsSamePlan(s, productHandle) && IsLiveState(s.State));

        if (existing is not null)
        {
            _logger.LogInformation(
                "User '{UserReference}' already holds subscription {SubscriptionId} for plan '{ProductHandle}'; returning it unchanged.",
                userReference, existing.Id, productHandle);

            return new SubscriptionResult(MapSubscription(existing), subscriber, customer.Id, isNewSubscription: false);
        }

        var created = await _client.CreateSubscriptionAsync(
            new NewMaxioSubscription(customer.Id, productHandle), cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Created Maxio subscription {SubscriptionId} for user '{UserReference}' on plan '{ProductHandle}' (customer {CustomerId}).",
            created.Id, userReference, productHandle, customer.Id);

        return new SubscriptionResult(MapSubscription(created), subscriber, customer.Id, isNewSubscription: true);
    }

    /// <summary>
    /// Finds the Maxio customer for the subscriber, creating it when missing. Creation is
    /// guarded by the customer <c>reference</c>, which the Maxio specification documents as
    /// unique: a concurrent create that loses the race is answered with 422, and the winner's
    /// customer is then re-fetched and used.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var existing = await _client.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        if (string.IsNullOrWhiteSpace(subscriber.Email))
        {
            throw new MaxioConfigurationException(
                $"Cannot create a Maxio customer for eShopOnWeb user '{subscriber.Reference}': " +
                "Maxio requires an email address and none is on file for this account.");
        }

        try
        {
            return await _client.CreateCustomerAsync(new NewMaxioCustomer
            {
                FirstName = subscriber.FirstName,
                LastName = subscriber.LastName,
                Email = subscriber.Email!,
                Reference = subscriber.Reference
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioBillingException ex) when (ex.StatusCode == 422)
        {
            var raced = await _client.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken).ConfigureAwait(false);
            if (raced is not null)
            {
                _logger.LogInformation(
                    "Maxio customer for user '{UserReference}' was created concurrently; using the existing customer {CustomerId}.",
                    subscriber.Reference, raced.Id);
                return raced;
            }

            throw;
        }
    }

    private string RequireProductFamilyHandle()
    {
        var familyHandle = _options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioConfigurationException(
                $"Maxio billing is not configured: '{MaxioOptions.SectionName}:ProductFamilyHandle' is missing. " +
                "Provide it via user-secrets, appsettings or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.");
        }

        return familyHandle;
    }

    private static void RequireUserReference(string userReference)
    {
        if (string.IsNullOrWhiteSpace(userReference))
        {
            throw new MaxioConfigurationException(
                "The authenticated user could not be determined from the request token.");
        }
    }

    /// <summary>
    /// The specification allows the product-family path parameter to be the family id or
    /// its handle prefixed with "handle:". Handles are stable across Maxio re-seeds
    /// (numeric ids are not), so the configured handle is always used.
    /// </summary>
    private static string FamilyPathSegment(string familyHandle) => $"handle:{familyHandle}";

    private static bool IsSamePlan(MaxioSubscription subscription, string productHandle) =>
        string.Equals(subscription.Product?.Handle, productHandle, StringComparison.OrdinalIgnoreCase);

    private static bool IsLiveState(string? state) =>
        state is null || !EndOfLifeStates.Contains(state);

    private static SubscriptionPlan MapPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Name = product.Name ?? string.Empty,
        Handle = product.Handle,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        InitialChargeInCents = product.InitialChargeInCents,
        TrialPriceInCents = product.TrialPriceInCents,
        RequireCreditCard = product.RequireCreditCard,
        Taxable = product.Taxable
    };

    private static SubscriptionInfo MapSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State ?? string.Empty,
        PlanName = subscription.Product?.Name,
        PlanHandle = subscription.Product?.Handle,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        NextBillingDate = subscription.CurrentPeriodEndsAt,
        CurrentPeriodStart = subscription.CurrentPeriodStartedAt,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt,
        Currency = subscription.Currency
    };
}