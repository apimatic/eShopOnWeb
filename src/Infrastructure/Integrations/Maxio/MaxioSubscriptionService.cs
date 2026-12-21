using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Integrations.Maxio;

/// <summary>
/// Implements the eShopOnWeb subscription feature on top of Maxio Advanced Billing.
///
/// Maxio is the system of record: the eShopOnWeb user id is encoded in the Maxio customer
/// <c>reference</c> (which Maxio guarantees to be unique) and in the subscription
/// <c>reference</c>. Those references, rather than a local table, make the flow idempotent
/// even when the app's database is ephemeral or the server restarts. Maxio's
/// <c>uniqueness_token</c> covers concurrent first-time requests.
/// </summary>
public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const string CustomerReferencePrefix = "eshop:";
    private const string RemittanceCollectionMethod = "remittance";
    private const int MaxCatalogPages = 20;
    private const int PageSize = 200;

    private readonly IMaxioApiClient _api;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _subscribeGates = new();

    public MaxioSubscriptionService(
        IMaxioApiClient api,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _api = api;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var options = ValidateOptions();
        var family = Uri.EscapeDataString(options.ProductFamilyHandle);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxCatalogPages; page++)
        {
            var products = await _api.GetAsync<List<MaxioProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}",
                cancellationToken);

            var pagePlans = products
                .Where(p => p.Product is not null
                            && !string.IsNullOrWhiteSpace(p.Product.Handle)
                            && string.IsNullOrEmpty(p.Product.ArchivedAt))
                .Select(p => new SubscriptionPlan(
                    p.Product!.Handle!,
                    p.Product.Name ?? p.Product.Handle!,
                    p.Product.Description,
                    p.Product.PriceInCents / 100m,
                    (int)p.Product.PriceInCents,
                    p.Product.Interval,
                    p.Product.IntervalUnit ?? string.Empty,
                    p.Product.RequireCreditCard))
                .ToList();

            plans.AddRange(pagePlans);

            if (products.Count < PageSize)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<SubscriptionResult> SubscribeAsync(
        SubscriptionCustomer customer,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        ValidateOptions();
        if (string.IsNullOrWhiteSpace(customer.UserId))
        {
            throw new MaxioPlanException("An authenticated eShopOnWeb user is required.");
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioPlanException("A plan handle is required.");
        }

        // Validate the requested plan before creating any Maxio customer.
        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new MaxioPlanException($"The plan '{planHandle}' is not available in the configured subscription catalog.");
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new MaxioPlanException($"The plan '{planHandle}' requires a payment method, which this API does not collect.");
        }

        var maxioCustomer = await EnsureCustomerAsync(customer, cancellationToken);
        var reference = SubscriptionReference(customer.UserId, plan.Handle);
        var gate = _subscribeGates.GetOrAdd(reference, _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken);
        try
        {
            var existing = await TryGetSubscriptionAsync(reference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Subscription {Reference} already exists; returning it without enrolling again", reference);
                return new SubscriptionResult(MapSubscription(existing), Created: false);
            }

            MaxioSubscriptionEnvelope created;
            try
            {
                created = await _api.PostAsync<MaxioSubscriptionEnvelope>(
                    "subscriptions.json",
                    new
                    {
                        subscription = new
                        {
                            product_handle = plan.Handle,
                            customer_id = maxioCustomer.Id,
                            reference,
                            payment_collection_method = RemittanceCollectionMethod
                        },
                        // Top-level, as required by Maxio's duplicate-prevention contract.
                        uniqueness_token = DeterministicToken("sub", reference)
                    },
                    cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode is 409 or 422)
            {
                // A duplicate submission means the first request may have succeeded.
                // Look it up (briefly allowing for read-after-write delay) before
                // deciding whether to surface an error.
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var raced = await TryGetSubscriptionAsync(reference, cancellationToken);
                    if (raced is not null)
                    {
                        _logger.LogInformation("Concurrent subscribe request for {Reference} won the race", reference);
                        return new SubscriptionResult(MapSubscription(raced), Created: false);
                    }

                    if (attempt < 2)
                    {
                        await Task.Delay(50, cancellationToken);
                    }
                }

                throw;
            }

            return new SubscriptionResult(MapSubscription(created), Created: true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<UserSubscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default)
    {
        ValidateOptions();
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new MaxioPlanException("An authenticated eShopOnWeb user is required.");
        }

        var reference = CustomerReference(userId);
        var customer = await _api.TryGetAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken);

        if (customer?.Customer is null)
        {
            return Array.Empty<UserSubscription>();
        }

        var subscriptions = await _api.GetAsync<List<MaxioSubscriptionEnvelope>>(
            $"customers/{customer.Customer.Id}/subscriptions.json",
            cancellationToken);

        return subscriptions
            .Where(s => s.Subscription is not null)
            .Select(s => MapSubscription(s))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionCustomer customer, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(customer.UserId);
        var existing = await _api.TryGetAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken);

        if (existing?.Customer is not null)
        {
            return existing.Customer;
        }

        var (firstName, lastName) = SplitName(customer);
        MaxioCustomerEnvelope created;
        try
        {
            created = await _api.PostAsync<MaxioCustomerEnvelope>(
                "customers.json",
                new
                {
                    customer = new
                    {
                        first_name = firstName,
                        last_name = lastName,
                        email = customer.Email,
                        reference
                    },
                    uniqueness_token = DeterministicToken("cust", reference)
                },
                cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is 409 or 422)
        {
            // Maxio permits exactly one customer per reference. Another request may have
            // created it between our lookup and POST.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var raced = await _api.TryGetAsync<MaxioCustomerEnvelope>(
                    $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
                    cancellationToken);
                if (raced?.Customer is not null)
                {
                    return raced.Customer;
                }

                if (attempt < 2)
                {
                    await Task.Delay(50, cancellationToken);
                }
            }

            throw;
        }

        return created.Customer ?? throw new MaxioApiException(502, "Maxio did not return the created customer.");
    }

    private async Task<MaxioSubscriptionEnvelope?> TryGetSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        return await _api.TryGetAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken);
    }

    private static UserSubscription MapSubscription(MaxioSubscriptionEnvelope envelope)
    {
        var subscription = envelope.Subscription!;
        var handle = subscription.Product?.Handle
                     ?? subscription.Reference?.Split(':').LastOrDefault()
                     ?? string.Empty;
        var priceInCents = (int)(subscription.ProductPriceInCents ?? 0);

        return new UserSubscription(
            subscription.Id,
            handle,
            subscription.Product?.Name,
            priceInCents / 100m,
            priceInCents,
            subscription.State ?? string.Empty,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.ActivatedAt,
            subscription.Customer?.Id ?? 0,
            subscription.Reference,
            subscription.PaymentCollectionMethod);
    }

    private static string CustomerReference(string userId) => CustomerReferencePrefix + userId;

    private static string SubscriptionReference(string userId, string planHandle) =>
        CustomerReference(userId) + ":" + planHandle;

    /// <summary>
    /// Maxio uniqueness tokens must be long, random-looking and stable for a given
    /// logical operation, so retries of an operation share the token. A truncated SHA-256
    /// of the deterministic reference satisfies that without storing any state locally.
    /// </summary>
    private static string DeterministicToken(string prefix, string reference)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(reference));
        return prefix + "-" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static (string FirstName, string LastName) SplitName(SubscriptionCustomer customer)
    {
        if (!string.IsNullOrWhiteSpace(customer.FirstName) && !string.IsNullOrWhiteSpace(customer.LastName))
        {
            return (Truncate(customer.FirstName), Truncate(customer.LastName));
        }

        var email = customer.Email ?? string.Empty;
        var parts = email.Split('@');
        var first = string.IsNullOrWhiteSpace(parts[0]) ? "eShop" : parts[0];
        var last = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Split('.')[0] : "Customer";
        return (Truncate(first), Truncate(last));
    }

    private static string Truncate(string value) => value.Length <= 40 ? value : value[..40];

    private MaxioOptions ValidateOptions()
    {
        var options = _options.Value;
        var missing = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            missing.Add("Maxio:ApiKey");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
        {
            missing.Add("Maxio:Subdomain");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            missing.Add("Maxio:ProductFamilyHandle");
        }

        if (missing.Count > 0)
        {
            throw new MaxioConfigurationException(
                "Maxio subscription billing is not configured. Missing: " + string.Join(", ", missing) + ".");
        }

        return options;
    }
}
