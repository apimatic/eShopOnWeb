using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// The eShopOnWeb identity of a shopper as it maps to a Maxio customer.
/// The customer reference is the application-side username, which is stable
/// across eShopOnWeb database restarts (unlike generated user GUIDs), so the
/// Maxio customer/subscription mapping survives in-memory database reseeds.
/// </summary>
public record MaxioCustomerIdentity(string Reference, string? Email)
{
    public static MaxioCustomerIdentity FromUser(string userName, string? email) =>
        new(userName, email ?? userName);
}

/// <summary>The configured plan catalog: product family plus its products.</summary>
public record MaxioPlansResult(MaxioProductFamily Family, IReadOnlyList<MaxioProduct> Products);

/// <summary>
/// Orchestrates the eShopOnWeb subscription flows against the Maxio Billing API:
/// plan listing and the idempotent "subscribe" hero flow.
/// </summary>
public class MaxioSubscriptionService
{
    private readonly IMaxioBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(IMaxioBillingClient client, IOptions<MaxioOptions> options, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Lists the subscription plans (products) of the configured product family.
    /// </summary>
    public async Task<MaxioPlansResult> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        _options.Validate();

        var family = await _client.GetProductFamilyAsync(_options.ProductFamilyHandle!, cancellationToken);
        var products = await _client.GetFamilyProductsAsync(_options.ProductFamilyHandle!, cancellationToken);

        // Only sellable (non-archived) products are offered as plans.
        var plans = products.Where(p => p.ArchivedAt is null).ToList();
        return new MaxioPlansResult(family, plans);
    }

    /// <summary>
    /// Idempotently subscribes the given eShopOnWeb user to a plan:
    /// 1. ensures a Maxio customer exists (looked up by reference, created on miss —
    ///    reference uniqueness is enforced by Maxio, so a race degrades to a re-lookup),
    /// 2. returns the customer's existing live subscription for the product if there is one,
    /// 3. otherwise creates the subscription with a deterministic duplicate-prevention
    ///    token, so concurrent double-clicks cannot create two subscriptions.
    /// </summary>
    public async Task<MaxioSubscriptionResult> SubscribeAsync(MaxioCustomerIdentity identity, string? productHandle, CancellationToken cancellationToken = default)
    {
        _options.Validate();

        var targetHandle = string.IsNullOrWhiteSpace(productHandle) ? _options.DefaultProductHandle : productHandle;
        if (string.IsNullOrWhiteSpace(targetHandle))
        {
            throw new InvalidOperationException(
                "No product specified for the subscription and 'Maxio:DefaultProductHandle' is not configured. " +
                "Pass a productHandle in the request or configure a default.");
        }

        var plans = await ListPlansAsync(cancellationToken);
        var product = plans.Products.FirstOrDefault(
            p => string.Equals(p.Handle, targetHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new MaxioProductNotFoundException(
                targetHandle, plans.Products.Select(p => p.Handle ?? string.Empty));

        _logger.LogInformation("Subscribing Maxio customer reference {Reference} to product {ProductHandle} (id {ProductId})",
            identity.Reference, product.Handle, product.Id);

        var customer = await EnsureCustomerAsync(identity, cancellationToken);

        // Idempotency guard: never create a second live subscription for the same product.
        var existing = await FindLiveSubscriptionAsync(customer.Id, product, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation("Customer {Reference} already has subscription {SubscriptionId} (state {State}) for product {ProductHandle}; returning it",
                identity.Reference, existing.Id, existing.State, product.Handle);
            return new MaxioSubscriptionResult(existing, wasNewlyCreated: false, customer);
        }

        var request = new MaxioCreateSubscriptionRequest
        {
            CustomerId = customer.Id,
            ProductHandle = product.Handle ?? targetHandle,
            Reference = $"{identity.Reference}:{product.Handle}",
            UniquenessToken = DeterministicUniquenessToken(identity.Reference, product.Handle ?? targetHandle),
            // eShopOnWeb signups carry no payment details; collect by invoice/remittance
            // so the subscription activates without card capture (configurable via
            // Maxio:PaymentCollectionMethod).
            PaymentCollectionMethod = _options.ResolvePaymentCollectionMethod()
        };

        try
        {
            var subscription = await _client.CreateSubscriptionAsync(request, cancellationToken);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} (state {State}) for customer {Reference}",
                subscription.Id, subscription.State, identity.Reference);
            return new MaxioSubscriptionResult(subscription, wasNewlyCreated: true, customer);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateSubmission)
        {
            // Another submission with the same deterministic token succeeded within the
            // 60-minute duplicate-prevention window. Return that subscription if we can
            // find it; otherwise (e.g. the previous one was canceled and the window is
            // stale) retry once with a fresh random token.
            _logger.LogInformation("Duplicate submission detected for {Reference}/{ProductHandle}; re-checking subscriptions",
                identity.Reference, product.Handle);

            var concurrent = await FindLiveSubscriptionAsync(customer.Id, product, cancellationToken);
            if (concurrent is not null)
            {
                return new MaxioSubscriptionResult(concurrent, wasNewlyCreated: false, customer);
            }

            // Not found yet: give an in-flight sibling request a moment to commit
            // before falling back to a fresh token (avoids a double create when the
            // stale-window retry path is exercised concurrently).
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            concurrent = await FindLiveSubscriptionAsync(customer.Id, product, cancellationToken);
            if (concurrent is not null)
            {
                return new MaxioSubscriptionResult(concurrent, wasNewlyCreated: false, customer);
            }

            request.UniquenessToken = Guid.NewGuid().ToString();
            var subscription = await _client.CreateSubscriptionAsync(request, cancellationToken);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} (state {State}) for customer {Reference} after duplicate-submission retry",
                subscription.Id, subscription.State, identity.Reference);
            return new MaxioSubscriptionResult(subscription, wasNewlyCreated: true, customer);
        }
    }

    /// <summary>
    /// Lists all subscriptions of the Maxio customer for the given eShopOnWeb user.
    /// Returns an empty list when no Maxio customer exists yet.
    /// </summary>
    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(MaxioCustomerIdentity identity, CancellationToken cancellationToken = default)
    {
        _options.Validate();

        var customer = await _client.FindCustomerByReferenceAsync(identity.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(MaxioCustomerIdentity identity, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerByReferenceAsync(identity.Reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            return await _client.CreateCustomerAsync(new MaxioCreateCustomerRequest
            {
                FirstName = ResolveFirstName(identity.Reference),
                LastName = ResolveLastName(identity.Reference),
                Email = identity.Email ?? identity.Reference,
                Organization = "eShopOnWeb",
                Reference = identity.Reference
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is 409 or 422)
        {
            // Lost a race to create the same reference concurrently: Maxio enforces
            // one customer per reference value, so re-lookup instead.
            _logger.LogInformation("Customer creation for reference {Reference} was rejected ({StatusCode}); re-looking up",
                identity.Reference, ex.StatusCode);

            var recovered = await _client.FindCustomerByReferenceAsync(identity.Reference, cancellationToken);
            if (recovered is not null)
            {
                return recovered;
            }

            throw new MaxioApiException(ex.StatusCode,
                $"Customer creation for reference '{identity.Reference}' was rejected and no customer could be found afterwards: {ex.Message}",
                ex.Errors);
        }
    }

    private async Task<MaxioSubscription?> FindLiveSubscriptionAsync(long customerId, MaxioProduct product, CancellationToken cancellationToken)
    {
        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(s =>
            s.IsActiveOrInProgress &&
            (string.Equals(s.Product?.Handle, product.Handle, StringComparison.OrdinalIgnoreCase) ||
             (s.Product?.Id is > 0 && s.Product.Id == product.Id)));
    }

    // Maxio rejects a repeated POST carrying the same uniqueness_token within 60
    // minutes (DuplicatePrevention), which deduplicates concurrent double-clicks.
    // The token is stable per (user, product, app process): concurrent requests
    // share it, while a restart (or a subscription canceled/purged earlier in the
    // same process) starts a fresh window instead of being blocked by a stale one.
    private static readonly Guid ProcessEpoch = Guid.NewGuid();

    private static string DeterministicUniquenessToken(string reference, string productHandle)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"eshoponweb|maxio|{reference}|{productHandle}|{ProcessEpoch}"));
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }

    // The seeded eShopOnWeb identities are email-like usernames ("demouser@microsoft.com").
    // Derive friendly name parts from them; a display name containing a space is split as-is.
    private static string ResolveFirstName(string reference)
    {
        var name = reference.Contains(' ')
            ? reference.Split(' ', 2, StringSplitOptions.TrimEntries)[0]
            : reference.Split('@')[0];
        return string.IsNullOrWhiteSpace(name) ? reference : name;
    }

    private static string ResolveLastName(string reference)
    {
        var parts = reference.Split(' ', 2, StringSplitOptions.TrimEntries);
        return parts.Length > 1 ? parts[1] : "Subscriber";
    }
}