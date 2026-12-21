using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Orchestrates the eShopOnWeb ↔ Maxio subscription flow on top of <see cref="MaxioClient"/>:
/// <list type="bullet">
/// <item><description>Lists the purchasable plans from the configured product family.</description></item>
/// <item><description>Ensures an idempotent Maxio customer for an eShopOnWeb user (lookup-by-reference, create-if-missing, race-safe).</description></item>
/// <item><description>Subscribes a user to a plan idempotently: an existing open subscription for the plan is returned instead of creating a duplicate,
/// and Maxio's uniqueness_token duplicate-prevention guards network-level retries.</description></item>
/// </list>
/// </summary>
public class MaxioBillingService
{
    /// <summary>Prefix for the Maxio customer reference derived from an eShopOnWeb user name.</summary>
    public const string CustomerReferencePrefix = "eshop-user-";

    /// <summary>
    /// Maxio subscription states that mean the subscription is still live. Anything not in the closed set
    /// (canceled/expired) is treated as open — the safe direction for duplicate prevention when Maxio adds states.
    /// </summary>
    private static readonly HashSet<string> ClosedStates = new(StringComparer.OrdinalIgnoreCase) { "canceled", "expired" };

    /// <summary>
    /// In-process gates keyed by Maxio customer reference so that concurrent sign-up requests for the same
    /// user (e.g. a double-clicked submit button) are serialized: the first creates, the second observes the
    /// created customer/subscription through the idempotency checks below and reuses it. A multi-instance
    /// deployment should back this with a distributed lock if stronger guarantees are required.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerGates = new(StringComparer.OrdinalIgnoreCase);

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioClient client, IOptions<MaxioOptions> options, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Lists the active (non-archived) plans of the configured product family.</summary>
    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await FetchActiveProductsAsync(cancellationToken);
        return products.Select(MapPlan).ToList();
    }

    /// <summary>
    /// Returns the caller's subscriptions (all states), oldest first. Returns an empty list when the caller
    /// does not have a Maxio customer yet — subscribing is what creates one.
    /// </summary>
    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var reference = BuildCustomerReference(userName);
        var customer = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _client.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderBy(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(s => MapSubscription(s, customer.Reference))
            .ToList();
    }

    /// <summary>Result of a subscribe attempt: whether a new subscription was created or an existing one reused.</summary>
    public sealed record SubscribeOutcome(bool NewlyCreated, MaxioSubscription Subscription);

    /// <summary>
    /// Ensures a Maxio customer exists for the user and subscribes them to the resolved plan.
    /// Idempotent: double-clicking (or retrying) never creates a second customer or a second open subscription
    /// for the same plan.
    /// </summary>
    public async Task<SubscribeOutcome> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken = default)
    {
        var reference = BuildCustomerReference(userName);
        var gate = CustomerGates.GetOrAdd(reference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await SubscribeCoreAsync(reference, planHandle, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SubscribeOutcome> SubscribeCoreAsync(string reference, string? planHandle, CancellationToken cancellationToken)
    {
        var customer = await EnsureCustomerForReferenceAsync(reference, cancellationToken);

        var products = await FetchActiveProductsAsync(cancellationToken);
        var plan = ResolvePlan(products, planHandle);

        // Idempotency guard 1: reuse an existing open subscription for the same plan.
        var subscriptions = await _client.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = subscriptions.FirstOrDefault(s => IsOpen(s.State) && SamePlan(s, plan));
        if (existing is not null)
        {
            _logger.LogInformation(
                "Customer {Reference} is already subscribed to plan {PlanHandle} (Maxio subscription {SubscriptionId}); reusing it.",
                reference, plan.Handle, existing.Id);
            return new SubscribeOutcome(false, existing);
        }

        // Idempotency guard 2: Maxio duplicate prevention via uniqueness_token (409 on replayed requests).
        var uniquenessToken = Guid.NewGuid().ToString();
        try
        {
            var created = await _client.CreateSubscriptionAsync(plan.Handle!, reference, uniquenessToken, cancellationToken);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state {State}) for customer {Reference} on plan {PlanHandle}.",
                created.Id, created.State, reference, plan.Handle);
            return new SubscribeOutcome(true, created);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // The uniqueness_token was already spent — the first request's outcome is unknown.
            // Per Maxio's documented recovery, read the customer's subscriptions back.
            _logger.LogWarning(
                "Duplicate submission detected creating a subscription for customer {Reference}; recovering by reading subscriptions back.",
                reference);
            var recovered = (await _client.ListSubscriptionsAsync(customer.Id, cancellationToken))
                .FirstOrDefault(s => IsOpen(s.State) && SamePlan(s, plan));
            if (recovered is not null)
            {
                return new SubscribeOutcome(false, recovered);
            }

            throw;
        }
    }

    /// <summary>
    /// Ensures a Maxio customer exists for the given eShopOnWeb user name, keyed by a deterministic reference
    /// value. See <see cref="EnsureCustomerForReferenceAsync"/>.
    /// </summary>
    public Task<MaxioCustomer> EnsureCustomerAsync(string userName, CancellationToken cancellationToken = default) =>
        EnsureCustomerForReferenceAsync(BuildCustomerReference(userName), cancellationToken);

    /// <summary>
    /// Ensures a Maxio customer exists for the given reference value. Lookup-first, create-if-missing;
    /// a concurrent create (422 "reference must be unique") is resolved by reading the customer back.
    /// </summary>
    public async Task<MaxioCustomer> EnsureCustomerForReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            // The reference embeds the sanitized user name; use it as the source for display name/email.
            var displayName = reference.StartsWith(CustomerReferencePrefix, StringComparison.OrdinalIgnoreCase)
                ? reference[CustomerReferencePrefix.Length..]
                : reference;
            var created = await _client.CreateCustomerAsync(BuildCustomerRequest(displayName, reference), cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} (reference {Reference}).", created.Id, reference);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Another request won the race and created the customer with this reference; read it back.
            var raced = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    /// <summary>
    /// Builds the deterministic Maxio customer reference for an eShopOnWeb user name.
    /// The user name is the identity carried in the JWT (ClaimTypes.Name); this app seeds user names that are email addresses.
    /// </summary>
    public static string BuildCustomerReference(string userName)
    {
        var sanitized = new string(userName.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c is '@' or '.' or '_' or '-' ? c : '-')
            .ToArray());
        return $"{CustomerReferencePrefix}{sanitized}";
    }

    private async Task<IReadOnlyList<MaxioProduct>> FetchActiveProductsAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                $"{MaxioOptions.SectionName}:ProductFamilyHandle is not configured; cannot resolve subscription plans.");
        }

        var products = await _client.ListProductsAsync($"handle:{_options.ProductFamilyHandle}", cancellationToken);
        var active = products.Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle)).ToList();
        if (active.Count == 0)
        {
            throw new MaxioApiException(
                HttpStatusCode.NotFound,
                new[] { $"No active subscription plans are configured in product family '{_options.ProductFamilyHandle}'." });
        }

        return active;
    }

    private MaxioProduct ResolvePlan(IReadOnlyList<MaxioProduct> products, string? planHandle)
    {
        if (!string.IsNullOrWhiteSpace(planHandle))
        {
            var match = products.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                throw new MaxioApiException(
                    HttpStatusCode.BadRequest,
                    new[] { $"Unknown subscription plan '{planHandle}'. Available plans: {string.Join(", ", products.Select(p => p.Handle))}." });
            }

            return match;
        }

        if (!string.IsNullOrWhiteSpace(_options.DefaultPlanHandle))
        {
            return ResolvePlan(products, _options.DefaultPlanHandle);
        }

        if (products.Count == 1)
        {
            return products[0];
        }

        throw new MaxioApiException(
            HttpStatusCode.BadRequest,
            new[] { $"The request did not specify a plan and the product family contains {products.Count} plans. " +
                      $"Specify 'planHandle' — available plans: {string.Join(", ", products.Select(p => p.Handle))}." });
    }

    private static MaxioCustomerRequest BuildCustomerRequest(string userName, string reference)
    {
        // The JWT carries the user name; this application seeds user names as email addresses.
        var isEmail = userName.Contains('@', StringComparison.Ordinal);
        var email = isEmail ? userName : $"{reference}@example.com";

        // Maxio requires a non-blank first and last name on customers. Derive both from the user name:
        // split on common name separators when present, otherwise fall back to deterministic placeholders.
        var namePart = isEmail ? userName.Split('@')[0] : userName;
        var tokens = namePart
            .Split('.', '-', '_', '+', ' ')
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .ToList();
        var firstName = tokens.Count > 0 ? tokens[0] : "eShop";
        var lastName = tokens.Count > 1 ? string.Join(" ", tokens.Skip(1)) : "Subscriber";

        return new MaxioCustomerRequest
        {
            Reference = reference,
            FirstName = Truncate(firstName, 100),
            LastName = Truncate(lastName, 100),
            Email = Truncate(email, 200),
            Organization = null
        };
    }

    private static string? Truncate(string? value, int maxLength) =>
        string.IsNullOrEmpty(value) ? value : (value.Length <= maxLength ? value : value[..maxLength]);

    private static bool IsOpen(string? state) => state is not null && !ClosedStates.Contains(state);

    private static bool SamePlan(MaxioSubscription subscription, MaxioProduct plan) =>
        string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);

    private static SubscriptionPlanDto MapPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        InitialChargeInCents = product.InitialChargeInCents,
        TrialPriceInCents = product.TrialPriceInCents,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        Taxable = product.Taxable ?? false,
        RequireCreditCard = product.RequireCreditCard ?? false,
        ProductFamilyHandle = product.ProductFamily?.Handle,
        ProductFamilyName = product.ProductFamily?.Name
    };

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, string? customerReference) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        PreviousState = subscription.PreviousState,
        PlanId = subscription.Product?.Id,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.Product?.PriceInCents ?? subscription.ProductPriceInCents,
        IntervalUnit = subscription.Product?.IntervalUnit,
        CurrentPeriodStart = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEnd = subscription.CurrentPeriodEndsAt,
        NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt,
        ExpiresAt = subscription.ExpiresAt,
        CanceledAt = subscription.CanceledAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
        CancellationMessage = subscription.CancellationMessage,
        ReasonCode = subscription.ReasonCode,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod,
        BalanceInCents = subscription.BalanceInCents,
        CustomerId = subscription.Customer?.Id,
        CustomerReference = subscription.Customer?.Reference ?? customerReference
    };
}