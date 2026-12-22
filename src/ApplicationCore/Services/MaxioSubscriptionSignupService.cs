using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Default <see cref="ISubscriptionSignupService"/> implementation.
///
/// Idempotency model:
/// - The Maxio customer for an eShopOnWeb user is keyed by a deterministic reference derived from
///   the user id; a conflicting create (lost race) is resolved by re-reading the winner.
/// - The Maxio subscription is keyed by a deterministic reference derived from the user id and the
///   product handle. An existing provisioned subscription for the same product is returned as-is,
///   and a conflicting create (lost race) is resolved by re-reading the winner. This makes a
///   double-clicked subscribe produce exactly one customer and one subscription.
/// </summary>
public class MaxioSubscriptionSignupService : ISubscriptionSignupService
{
    private const string CustomerReferencePrefix = "eshop-";
    private const string SubscriptionReferencePrefix = "eshop-";
    private const string OrganizationName = "eShopOnWeb";

    // Maxio product handles are slug-like; user-supplied handles are validated so they can safely
    // be embedded into deterministic subscription references.
    private static readonly Regex ValidProductHandle = new("^[A-Za-z0-9_-]{1,128}$", RegexOptions.Compiled);

    private readonly IMaxioBillingClient _billingClient;
    private readonly MaxioSettings _settings;

    public MaxioSubscriptionSignupService(IMaxioBillingClient billingClient, IOptions<MaxioSettings> settings)
    {
        _billingClient = billingClient ?? throw new ArgumentNullException(nameof(billingClient));
        _settings = settings?.Value ?? throw new ArgumentNullException(nameof(settings));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();
        var products = await _billingClient.ListProductFamilyProductsAsync(familyHandle, cancellationToken);
        return products.Where(p => p.ArchivedAt == null).ToList();
    }

    public async Task<MaxioSubscription> SubscribeAsync(
        string userId,
        string email,
        string userName,
        string productHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user identity is required to subscribe.", nameof(userId));
        }

        if (string.IsNullOrWhiteSpace(productHandle) || !ValidProductHandle.IsMatch(productHandle))
        {
            throw new ArgumentException(
                $"A valid product handle is required. Look up available plans via GET /api/subscription-plans.",
                nameof(productHandle));
        }

        var customer = await EnsureCustomerAsync(userId, email, userName, cancellationToken);

        var subscriptions = await _billingClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        var subscriptionReference = BuildSubscriptionReference(userId, productHandle);
        var existingForReference = subscriptions
            .Where(s => string.Equals(s.Reference, subscriptionReference, StringComparison.Ordinal))
            .OrderByDescending(s => s.Id)
            .FirstOrDefault(s => s.IsProvisioned);
        if (existingForReference != null)
        {
            return existingForReference;
        }

        // Never enroll the same user into the same product twice, even if the existing
        // subscription was created outside this app (e.g. in the Maxio UI).
        var existingForProduct = subscriptions
            .Where(s => s.IsProvisioned && IsSameProduct(s, productHandle))
            .OrderByDescending(s => s.Id)
            .FirstOrDefault();
        if (existingForProduct != null)
        {
            return existingForProduct;
        }

        var product = await ResolveProductAsync(productHandle, cancellationToken);
        var paymentCollectionMethod = await ResolvePaymentCollectionMethodAsync(product, cancellationToken);

        return await CreateSubscriptionWithConflictRecoveryAsync(
            customer.Reference ?? CustomerReference(userId),
            productHandle,
            subscriptionReference,
            paymentCollectionMethod,
            customer.Id,
            cancellationToken);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListMySubscriptionsAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user identity is required to list subscriptions.", nameof(userId));
        }

        var customer = await _billingClient.FindCustomerByReferenceAsync(CustomerReference(userId), cancellationToken);
        if (customer == null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        var subscriptions = await _billingClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.Id).ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string userId, string email, string userName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new MaxioApiException(400, new[] { "The authenticated user has no e-mail address; re-authenticate to obtain a token with an email claim." });
        }

        var reference = CustomerReference(userId);
        var existing = await _billingClient.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        var (firstName, lastName) = SplitDisplayName(userName);
        try
        {
            return await _billingClient.CreateCustomerAsync(
                new MaxioCustomerDetails(reference, email, firstName, lastName, OrganizationName),
                cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422 && IsReferenceConflict(ex))
        {
            // Lost a create race (e.g. a double-clicked request that got past the read): adopt the winner.
            var winner = await _billingClient.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (winner != null)
            {
                return winner;
            }

            throw;
        }
    }

    private async Task<MaxioProduct> ResolveProductAsync(string productHandle, CancellationToken cancellationToken)
    {
        var familyHandle = RequireProductFamilyHandle();
        var products = await _billingClient.ListProductFamilyProductsAsync(familyHandle, cancellationToken);
        var product = products.FirstOrDefault(p =>
            string.Equals(p.Handle, productHandle, StringComparison.OrdinalIgnoreCase) && p.ArchivedAt == null);
        if (product == null)
        {
            throw new MaxioApiException(404, new[] { $"Product '{productHandle}' was not found in product family '{familyHandle}'." });
        }

        return product;
    }

    /// <summary>
    /// Chooses how the subscription is collected at signup. Products configured to not require a
    /// payment method must not attempt to capture one at signup; on sites with relationship
    /// invoicing enabled that means signing up with remittance collection, which leaves the
    /// initial balance open instead of demanding a card. Otherwise the site default applies.
    /// </summary>
    private async Task<string?> ResolvePaymentCollectionMethodAsync(MaxioProduct product, CancellationToken cancellationToken)
    {
        if (product.RequireCreditCard)
        {
            return null;
        }

        var siteInfo = await _billingClient.GetSiteInfoAsync(cancellationToken);
        return siteInfo.RelationshipInvoicingEnabled ? "remittance" : null;
    }

    private async Task<MaxioSubscription> CreateSubscriptionWithConflictRecoveryAsync(
        string customerReference,
        string productHandle,
        string subscriptionReference,
        string? paymentCollectionMethod,
        int customerId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _billingClient.CreateSubscriptionAsync(
                new MaxioSubscriptionDetails(customerReference, productHandle, subscriptionReference, paymentCollectionMethod),
                cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422 && IsReferenceConflict(ex))
        {
            var subscriptions = await _billingClient.ListCustomerSubscriptionsAsync(customerId, cancellationToken);

            // Lost a create race: adopt the winner if it is provisioned.
            var winner = subscriptions
                .Where(s => string.Equals(s.Reference, subscriptionReference, StringComparison.Ordinal) && s.IsProvisioned)
                .OrderByDescending(s => s.Id)
                .FirstOrDefault();
            if (winner != null)
            {
                return winner;
            }

            // The reference is taken by a canceled/expired subscription (the user previously
            // unsubscribed). Retry once with a suffixed reference so re-subscribing works.
            var retryReference = subscriptionReference + "-re" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
            return await _billingClient.CreateSubscriptionAsync(
                new MaxioSubscriptionDetails(customerReference, productHandle, retryReference, paymentCollectionMethod),
                cancellationToken);
        }
    }

    private static bool IsSameProduct(MaxioSubscription subscription, string productHandle) =>
        subscription.Product != null &&
        string.Equals(subscription.Product.Handle, productHandle, StringComparison.OrdinalIgnoreCase);

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new MaxioNotConfiguredException(
                $"{MaxioSettings.ConfigSectionName}:ProductFamilyHandle must be configured to use Maxio subscription billing.");
        }

        return _settings.ProductFamilyHandle!;
    }

    private static string CustomerReference(string userId) => CustomerReferencePrefix + userId;

    private static string BuildSubscriptionReference(string userId, string productHandle) =>
        SubscriptionReferencePrefix + userId + "-" + productHandle;

    private static bool IsReferenceConflict(MaxioApiException ex) =>
        ex.Errors.Any(e => e.Contains("must be unique", StringComparison.OrdinalIgnoreCase) ||
                           e.Contains("has been taken", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// eShopOnWeb's Identity profile carries no given/family name fields, so display names for the
    /// Maxio customer are derived from the account user name.
    /// </summary>
    private static (string FirstName, string LastName) SplitDisplayName(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return ("eShopOnWeb", "User");
        }

        var atIndex = userName.IndexOf('@');
        var localPart = atIndex > 0 ? userName.Substring(0, atIndex) : userName;
        return (localPart, userName);
    }
}