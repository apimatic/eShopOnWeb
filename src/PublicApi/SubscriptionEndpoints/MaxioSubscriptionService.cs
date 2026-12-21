using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscribeResult> SubscribeAsync(
        string userId, string userName, string email, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionView>> GetSubscriptionsForUserAsync(
        string userId, CancellationToken cancellationToken);
}

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string message) : base(message) { }
}

public sealed class SubscriptionPlanUnavailableException : Exception
{
    public SubscriptionPlanUnavailableException(string message) : base(message) { }
}

/// <summary>
/// Orchestrates the subscribe flow. Maxio is the system of record: the link to the
/// eShopOnWeb user is expressed as stable Maxio references derived from the user id,
/// so no local user-id-to-subscription table is required.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionBillingService
{
    private const string CustomerReferencePrefix = "eshop-user:";
    private const string SubscriptionReferencePrefix = "eshop-sub:";
    private const int PageSize = 200;

    private readonly MaxioBillingClient _client;
    private readonly MaxioSettings _settings;

    public MaxioSubscriptionService(MaxioBillingClient client, IOptions<MaxioSettings> settings)
    {
        _client = client;
        _settings = settings.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        var familyPath = $"product_families/handle:{Uri.EscapeDataString(_settings.ProductFamilyHandle)}/products.json";

        for (var page = 1; ; page++)
        {
            using var document = await _client.GetAsync(
                $"{familyPath}?page={page}&per_page={PageSize}", cancellationToken).ConfigureAwait(false);
            if (document is null)
            {
                break;
            }

            var products = Deserialize<List<MaxioProductEnvelope>>(document)
                ?? throw new InvalidOperationException("Unexpected Maxio product catalog response.");
            if (products.Count == 0)
            {
                break;
            }

            foreach (var product in products.Select(p => p.Product))
            {
                if (string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents,
                    Money.Format(product.PriceInCents),
                    product.Interval,
                    product.IntervalUnit ?? "month",
                    product.ProductPricePointName,
                    product.RequireCreditCard));
            }

            if (products.Count < PageSize)
            {
                break;
            }
        }

        return plans.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userId, string userName, string email, string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user id is required.", nameof(userId));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var subscriptionReference = $"{SubscriptionReferencePrefix}{userId}:{planHandle}";

        // A second click (or a retry after a lost response) finds the subscription
        // already created for this user + plan and returns it instead of creating another.
        var existing = await FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return new SubscribeResult(existing, false);
        }

        var product = await LoadPlanAsync(planHandle, cancellationToken).ConfigureAwait(false);
        var customerId = await EnsureCustomerAsync(userId, userName, email, cancellationToken).ConfigureAwait(false);
        var paymentCollectionMethod = await GetInvoicePaymentCollectionMethodAsync(cancellationToken).ConfigureAwait(false);

        JsonDocument created;
        try
        {
            created = await _client.PostAsync(
                "subscriptions.json",
                new
                {
                    subscription = new
                    {
                        product_handle = planHandle,
                        customer_id = customerId,
                        reference = subscriptionReference,
                        // The site decides whether invoice billing is called remittance
                        // (Relationship Invoicing) or invoice (statements architecture).
                        // Invoice billing needs no card capture or 3-DS.
                        payment_collection_method = paymentCollectionMethod
                    }
                },
                UniqueToken($"subscription:{subscriptionReference}"),
                cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateSubmission)
        {
            // The duplicate-prevention token means a previous attempt reached Maxio.
            // Reconcile by reading the resource back, never by blind retry.
            var reconciled = await FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken).ConfigureAwait(false);
            if (reconciled is not null)
            {
                return new SubscribeResult(reconciled, false);
            }

            throw;
        }

        using (created)
        {
            var subscription = Deserialize<MaxioSubscriptionEnvelope>(created)?.Subscription
                               ?? throw new InvalidOperationException("Unexpected Maxio subscription response.");

            // Confirm the authoritative state, price and next billing date after creation.
            using var readBack = await _client.GetAsync(
                $"subscriptions/{subscription.Id}.json", cancellationToken).ConfigureAwait(false);
            var confirmed = readBack is null
                ? subscription
                : Deserialize<MaxioSubscriptionEnvelope>(readBack)?.Subscription ?? subscription;

            return new SubscribeResult(ToView(confirmed, product), true);
        }
    }

    public async Task<IReadOnlyList<SubscriptionView>> GetSubscriptionsForUserAsync(
        string userId, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(userId);
        using var customerDocument = await _client.GetAsync(
            $"customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}", cancellationToken).ConfigureAwait(false);
        if (customerDocument is null)
        {
            return Array.Empty<SubscriptionView>();
        }

        var customer = Deserialize<MaxioCustomerEnvelope>(customerDocument)?.Customer
                       ?? throw new InvalidOperationException("Unexpected Maxio customer response.");

        var subscriptions = new List<SubscriptionView>();
        for (var page = 1; ; page++)
        {
            using var document = await _client.GetAsync(
                $"customers/{customer.Id}/subscriptions.json?page={page}&per_page={PageSize}", cancellationToken).ConfigureAwait(false);
            if (document is null)
            {
                break;
            }

            var items = Deserialize<List<MaxioSubscriptionEnvelope>>(document)
                        ?? throw new InvalidOperationException("Unexpected Maxio subscription list response.");
            if (items.Count == 0)
            {
                break;
            }

            subscriptions.AddRange(items
                .Select(item => item.Subscription)
                .Where(subscription => subscription.Reference?.StartsWith(
                    $"{SubscriptionReferencePrefix}{userId}:", StringComparison.Ordinal) == true)
                .Select(subscription => ToView(subscription, subscription.Product)));

            if (items.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions.OrderByDescending(s => s.Id).ToList();
    }

    private async Task<MaxioProduct> LoadPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        using var document = await _client.GetAsync(
            $"products/handle/{Uri.EscapeDataString(planHandle)}.json", cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            throw new SubscriptionPlanNotFoundException($"No Maxio plan with handle '{planHandle}' was found.");
        }

        var product = Deserialize<MaxioProduct>(document.RootElement.GetProperty("product"))
                      ?? throw new InvalidOperationException("Unexpected Maxio product response.");

        if (product.ArchivedAt is not null ||
            !string.Equals(product.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
        {
            throw new SubscriptionPlanUnavailableException(
                $"Plan '{planHandle}' is not an active plan in the configured product family.");
        }

        return product;
    }

    private async Task<string> GetInvoicePaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        using var document = await _client.GetAsync("site.json", cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            throw new InvalidOperationException("Maxio site settings could not be read.");
        }

        var site = Deserialize<MaxioSiteEnvelope>(document)?.Site
                   ?? throw new InvalidOperationException("Unexpected Maxio site response.");

        // Both values are accepted by Maxio, but only one is valid per site architecture.
        // See the Billing API announcement "Payment Collection Validation Changes".
        return site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
    }

    private async Task<long> EnsureCustomerAsync(
        string userId, string userName, string email, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var existing = await FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing.Id;
        }

        var localPart = email.Split('@', 2)[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? userName : localPart;
        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShop";
        }

        try
        {
            using var created = await _client.PostAsync(
                "customers.json",
                new
                {
                    customer = new
                    {
                        first_name = firstName,
                        last_name = "Subscriber",
                        email,
                        reference
                    }
                },
                UniqueToken($"customer:{reference}"),
                cancellationToken).ConfigureAwait(false);

            return Deserialize<MaxioCustomerEnvelope>(created)?.Customer.Id
                   ?? throw new InvalidOperationException("Unexpected Maxio customer response.");
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            // Another request may have created the customer concurrently. Maxio enforces
            // a unique customer reference, so reconcile with a lookup.
            var reconciled = await FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
            if (reconciled is not null)
            {
                return reconciled.Id;
            }

            throw;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerByReferenceAsync(
        string reference, CancellationToken cancellationToken)
    {
        using var document = await _client.GetAsync(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken).ConfigureAwait(false);
        return document is null ? null : Deserialize<MaxioCustomerEnvelope>(document)?.Customer;
    }

    private async Task<SubscriptionView?> FindSubscriptionByReferenceAsync(
        string reference, CancellationToken cancellationToken)
    {
        using var document = await _client.GetAsync(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken).ConfigureAwait(false);
        if (document is null || !document.RootElement.TryGetProperty("subscription", out var element))
        {
            return null;
        }

        var subscription = Deserialize<MaxioSubscription>(element);
        return subscription is null ? null : ToView(subscription, subscription.Product);
    }

    private static SubscriptionView ToView(MaxioSubscription subscription, MaxioProduct? product)
    {
        var cents = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : product?.PriceInCents ?? 0;

        return new SubscriptionView(
            subscription.Id,
            product?.Handle,
            product?.Name ?? "Maxio subscription",
            cents,
            Money.Format(cents),
            subscription.State ?? "unknown",
            subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            subscription.ActivatedAt ?? subscription.CreatedAt,
            subscription.Reference);
    }

    private static string CustomerReference(string userId) => $"{CustomerReferencePrefix}{userId}";

    /// <summary>
    /// A long, deterministic duplicate-prevention token. The same logical operation
    /// always produces the same token, so retries within Maxio's 60-minute window are
    /// rejected with 409 and can be reconciled by reference.
    /// </summary>
    private static string UniqueToken(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static T? Deserialize<T>(JsonElement element) =>
        JsonSerializer.Deserialize<T>(element, MaxioJson.Options);

    private static T? Deserialize<T>(JsonDocument document) =>
        Deserialize<T>(document.RootElement);
}
