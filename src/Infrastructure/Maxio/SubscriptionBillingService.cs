using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <inheritdoc />
public class SubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>
    /// Maxio subscription states that are end-of-life. A subscription in one of these states does not
    /// count as "already subscribed", so the user is allowed to subscribe again.
    /// </summary>
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended",
        "suspended"
    };

    /// <summary>
    /// Collection method used when enrolling. "remittance" (relationship invoicing) lets a subscription
    /// be created without a payment profile on file, which matches eShopOnWeb plans that are configured
    /// with no payment method required (no card capture / 3-D Secure in this flow).
    /// </summary>
    private const string PaymentCollectionMethod = "remittance";

    private readonly IMaxioBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(IMaxioBillingClient client, IOptions<MaxioOptions> options, ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioProduct>> ListAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = EnsureProductFamilyConfigured();

        var products = await _client.ListProductsAsync(familyHandle, cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<SubscriptionEnrollment> SubscribeAsync(
        string userId,
        string userName,
        string? productHandle,
        long? productId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user id is required.", nameof(userId));
        }

        if (string.IsNullOrWhiteSpace(productHandle) && productId is null)
        {
            throw new ArgumentException("Either a product handle or a product id is required.", nameof(productHandle));
        }

        // 1. Resolve the plan up front when identified by handle, so an unknown plan produces a clear
        //    404 instead of an opaque upstream validation error.
        if (!string.IsNullOrWhiteSpace(productHandle))
        {
            var plan = await _client.GetProductByHandleAsync(productHandle!, cancellationToken);
            if (plan is null)
            {
                throw new MaxioApiException(
                    StatusCodes.NotFound,
                    new[] { $"Plan '{productHandle}' was not found in product family '{EnsureProductFamilyConfigured()}'." });
            }
        }

        // 2. Ensure the Maxio customer exists, keyed by the eShopOnWeb user id (idempotent).
        var customer = await EnsureCustomerAsync(userId, userName, cancellationToken);

        // 3. Reuse an existing, non-ended subscription to the same plan. This is what makes a repeated
        //    subscribe request (double-clicked button, retried call) safe: no second subscription is created.
        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = subscriptions.FirstOrDefault(subscription =>
            !IsEnded(subscription.State) && MatchesPlan(subscription, productHandle, productId));

        if (existing is not null)
        {
            _logger.LogInformation(
                "User {UserId} already has subscription {SubscriptionId} (state {State}) for the requested plan; returning it without creating a new one.",
                userId, existing.Id, existing.State);
            return new SubscriptionEnrollment(existing, Created: false);
        }

        // 4. Enroll the customer in the plan. A fresh uniqueness_token guards against duplicate creation
        //    if the request is retried after an ambiguous failure (Maxio rejects a replayed token with 409).
        var created = await _client.CreateSubscriptionAsync(new NewMaxioSubscription
        {
            ProductHandle = productHandle,
            ProductId = productId,
            CustomerId = customer.Id,
            PaymentCollectionMethod = PaymentCollectionMethod,
            UniquenessToken = Guid.NewGuid().ToString()
        }, cancellationToken);

        _logger.LogInformation(
            "Created subscription {SubscriptionId} (state {State}) for user {UserId} on plan {PlanHandle}.",
            created.Id, created.State, userId, productHandle ?? created.Product?.Handle);

        return new SubscriptionEnrollment(created, Created: true);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>> ListUserSubscriptionsAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user id is required.", nameof(userId));
        }

        var customer = await _client.FindCustomerByReferenceAsync(userId, cancellationToken);
        if (customer is null)
        {
            // The user has never subscribed — no Maxio customer exists yet.
            return Array.Empty<MaxioSubscription>();
        }

        return await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
    }

    /// <summary>
    /// Finds the Maxio customer for the given eShopOnWeb user id, creating it when absent.
    /// The customer reference is unique in Maxio, so a concurrent create (422 "must be unique")
    /// is resolved by re-reading the customer that won the race.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(string userId, string userName, CancellationToken cancellationToken)
    {
        var existing = await _client.FindCustomerByReferenceAsync(userId, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var created = await _client.CreateCustomerAsync(new NewMaxioCustomer
            {
                // In eShopOnWeb the user name is the user's email address.
                Email = userName,
                FirstName = GetFirstName(userName),
                LastName = "eShopOnWeb",
                Reference = userId
            }, cancellationToken);

            _logger.LogInformation("Created Maxio customer {CustomerId} for user {UserId}.", created.Id, userId);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == StatusCodes.UnprocessableEntity &&
                                           ex.Errors.Any(error => error.Contains("must be unique", StringComparison.OrdinalIgnoreCase)))
        {
            // Another request created this customer between our lookup and our create — use it.
            var raced = await _client.FindCustomerByReferenceAsync(userId, cancellationToken);
            if (raced is null)
            {
                throw;
            }

            _logger.LogInformation("Maxio customer for user {UserId} was created concurrently; reusing customer {CustomerId}.", userId, raced.Id);
            return raced;
        }
    }

    private string EnsureProductFamilyConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioApiException(
                StatusCodes.ServiceUnavailable,
                new[] { "Maxio:ProductFamilyHandle is not configured; the subscription plans cannot be resolved." });
        }

        return _options.ProductFamilyHandle!;
    }

    private static bool IsEnded(string? state) => state is not null && EndedStates.Contains(state);

    private static bool MatchesPlan(MaxioSubscription subscription, string? productHandle, long? productId)
    {
        var product = subscription.Product;
        if (product is null)
        {
            // Subscriptions built without a catalog product (new Catalog experience) cannot be
            // matched to a plan; treat them as non-matching.
            return false;
        }

        if (!string.IsNullOrWhiteSpace(productHandle))
        {
            return string.Equals(product.Handle, productHandle, StringComparison.OrdinalIgnoreCase);
        }

        return productId is not null && product.Id == productId;
    }

    private static string GetFirstName(string userName)
    {
        var atIndex = userName.IndexOf('@');
        var localPart = atIndex > 0 ? userName.Substring(0, atIndex) : userName;
        return string.IsNullOrWhiteSpace(localPart) ? "eShopOnWeb" : localPart;
    }

    private static class StatusCodes
    {
        public const int NotFound = 404;
        public const int ServiceUnavailable = 503;
        public const int UnprocessableEntity = 422;
    }
}