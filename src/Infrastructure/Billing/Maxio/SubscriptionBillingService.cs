using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Orchestrates the Maxio subscription billing flow. Maxio is the system of record:
/// the eShopOnWeb user is mapped to a Maxio customer through the customer's unique
/// <c>reference</c> field, and each user + plan enrollment is mapped through the
/// subscription's <c>reference</c> field. Both references are derived deterministically
/// from the authenticated user name and the plan's stable API handle, so enrollment is
/// idempotent even when application state (e.g. an in-memory database) is lost, and a
/// double-clicked Subscribe button can never create duplicate customers/subscriptions.
/// </summary>
public class SubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Namespace prefix for every reference this app creates in Maxio.</summary>
    private const string ReferencePrefix = "eshoponweb";

    private readonly IMaxioClient _maxioClient;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<SubscriptionBillingService> _logger;

    /// <summary>Serializes enrollment per user so near-simultaneous requests can't race.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userLocks = new();

    public SubscriptionBillingService(IMaxioClient maxioClient, IOptions<MaxioOptions> options, IAppLogger<SubscriptionBillingService> logger)
    {
        _maxioClient = maxioClient;
        _options = options.Value; // resolves validated options; fails fast when misconfigured
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioProduct>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var productFamilyHandle = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.InternalServerError,
                $"Maxio configuration is incomplete: '{MaxioOptions.SectionName}:ProductFamilyHandle' must be set.");
        }

        var products = await _maxioClient.ListProductsForProductFamilyAsync(productFamilyHandle, cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Handle, StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<SubscriptionResult> SubscribeAsync(string userName, string? email, string productHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required to subscribe.", nameof(userName));
        }

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A plan (product) handle is required to subscribe.", nameof(productHandle));
        }

        productHandle = productHandle.Trim();

        var product = await ValidatePlanAsync(productHandle, cancellationToken);

        var customerEmail = ResolveEmail(userName, email);

        var lockKey = userName;
        var userLock = _userLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(userName, customerEmail, cancellationToken);
            return await EnsureSubscriptionAsync(userName, productHandle, customer, cancellationToken);
        }
        finally
        {
            userLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required.", nameof(userName));
        }

        var customer = await _maxioClient.GetCustomerByReferenceAsync(BuildCustomerReference(userName), cancellationToken);
        if (customer is null)
        {
            // The user has never subscribed: no Maxio customer exists yet.
            return Array.Empty<MaxioSubscription>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<MaxioProduct> ValidatePlanAsync(string productHandle, CancellationToken cancellationToken)
    {
        var product = await _maxioClient.GetProductByHandleAsync(productHandle, cancellationToken);

        if (product is null)
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.NotFound,
                $"Plan '{productHandle}' was not found in Maxio. Use GET /api/subscription-plans to list available plans.");
        }

        if (product.ArchivedAt is not null)
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.BadRequest,
                $"Plan '{productHandle}' is archived and no longer available for subscription.");
        }

        var configuredFamily = _options.ProductFamilyHandle;
        if (!string.IsNullOrWhiteSpace(configuredFamily) &&
            !string.Equals(product.ProductFamily?.Handle, configuredFamily, StringComparison.OrdinalIgnoreCase))
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.BadRequest,
                $"Plan '{productHandle}' does not belong to the configured product family '{configuredFamily}'.");
        }

        return product;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string userName, string email, CancellationToken cancellationToken)
    {
        var customerReference = BuildCustomerReference(userName);

        var existing = await _maxioClient.GetCustomerByReferenceAsync(customerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = SplitName(email);

        try
        {
            var created = await _maxioClient.CreateCustomerAsync(firstName, lastName, email, customerReference, cancellationToken);
            _logger.LogInformation("Created Maxio customer {Reference} for eShopOnWeb user {UserName}.", customerReference, userName);
            return created;
        }
        catch (MaxioApiException ex) when (ex.HttpStatus == 422)
        {
            // Maxio enforces one customer per reference. A 422 here most likely means a
            // concurrent request won the race and created the customer first — re-check.
            var raced = await _maxioClient.GetCustomerByReferenceAsync(customerReference, cancellationToken);
            if (raced is not null)
            {
                _logger.LogWarning("Maxio customer creation for {Reference} lost a creation race; using the existing customer.", customerReference);
                return raced;
            }

            throw;
        }
    }

    private async Task<SubscriptionResult> EnsureSubscriptionAsync(
        string userName, string productHandle, MaxioCustomer customer, CancellationToken cancellationToken)
    {
        var subscriptionReference = BuildSubscriptionReference(userName, productHandle);

        var existing = await _maxioClient.GetSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation("eShopOnWeb user {UserName} is already subscribed to plan '{ProductHandle}' (subscription {SubscriptionId}, state {State}).",
                userName, productHandle, existing.Id, existing.State ?? "unknown");
            return new SubscriptionResult(existing, wasCreated: false);
        }

        try
        {
            var created = await _maxioClient.CreateSubscriptionAsync(
                productHandle,
                customer.Reference ?? BuildCustomerReference(userName),
                subscriptionReference,
                BuildSignupCardAttributes(),
                cancellationToken);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for eShopOnWeb user {UserName} on plan '{ProductHandle}'.",
                created.Id, userName, productHandle);
            return new SubscriptionResult(created, wasCreated: true);
        }
        catch (MaxioApiException ex) when (ex.HttpStatus == 422)
        {
            // Another concurrent request may have created the same subscription first — re-check.
            var raced = await _maxioClient.GetSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (raced is not null)
            {
                _logger.LogWarning("Subscription creation for {Reference} lost a creation race; using the existing subscription.", subscriptionReference);
                return new SubscriptionResult(raced, wasCreated: false);
            }

            throw;
        }
    }

    private static string BuildCustomerReference(string userName) => $"{ReferencePrefix}:{userName}";

    private static string BuildSubscriptionReference(string userName, string productHandle) =>
        $"{ReferencePrefix}:{userName}:{productHandle}";

    /// <summary>
    /// When a sandbox/demo card is configured ('Maxio:SignupCardNumber'), attach it at
    /// subscription creation through the spec's native credit_card_attributes payload.
    /// Some Maxio sites enforce "a payment method must be on file" when a subscription
    /// is created with a balance due at signup. The expiry is deliberately far in the
    /// future: the configured value is a sandbox test card (e.g. a gateway test number),
    /// never production card data. When unset, signup is attempted card-free and any
    /// Maxio rejection is surfaced to the caller unchanged.
    /// </summary>
    private MaxioCreditCardAttributes? BuildSignupCardAttributes()
    {
        if (string.IsNullOrWhiteSpace(_options.SignupCardNumber))
        {
            return null;
        }

        return new MaxioCreditCardAttributes
        {
            FullNumber = _options.SignupCardNumber.Trim(),
            ExpirationMonth = 12,
            ExpirationYear = DateTime.UtcNow.Year + 5
        };
    }

    private static string ResolveEmail(string userName, string? email)
    {
        if (!string.IsNullOrWhiteSpace(email))
        {
            return email.Trim();
        }

        // Fall back to the user name, which is an email address in this application.
        if (userName.Contains('@', StringComparison.Ordinal))
        {
            return userName.Trim();
        }

        throw new SubscriptionBillingException((int)HttpStatusCode.BadRequest,
            "Could not determine an email address for the authenticated user; a Maxio customer requires one.");
    }

    /// <summary>
    /// Derives Maxio customer first/last names from an email address (or user name):
    /// the local part is split on common separators ('.', '_', '-', '+'); the first
    /// token becomes the first name, the second the last name (repeated when absent,
    /// since Maxio requires both).
    /// </summary>
    internal static (string FirstName, string LastName) SplitName(string emailOrUserName)
    {
        var localPart = emailOrUserName.Split('@')[0];
        var tokens = localPart.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);

        var firstName = tokens.Length > 0 ? Capitalize(tokens[0]) : Capitalize(localPart);
        var lastName = tokens.Length > 1 ? Capitalize(tokens[1]) : firstName;

        return (firstName, lastName);
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value.Substring(1);
}