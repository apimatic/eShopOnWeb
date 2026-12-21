using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

/// <summary>
/// Subscription capability backed by Maxio Advanced Billing. Maxio is the system
/// of record: stable references derived from the eShopOnWeb identity are used to
/// reconcile customers and subscriptions instead of storing numeric Maxio IDs.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const string CustomerReferencePrefix = "eshoponweb:user:";
    private const string SubscriptionReferencePrefix = "eshoponweb:subscription:";
    private const string CollectionMethod = "remittance";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    private readonly IMaxioClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(IMaxioClient client, IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = Uri.EscapeDataString(_settings.ProductFamilyHandle);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{familyHandle}/products.json?per_page={PageSize}&page={page}";
            var payload = await _client.GetAsync(path, cancellationToken);
            if (payload.ValueKind != JsonValueKind.Array)
            {
                throw new MaxioApiException(502, "Maxio returned an unexpected product family response.");
            }

            var pageCount = 0;
            foreach (var wrapper in payload.EnumerateArray())
            {
                if (!wrapper.TryGetProperty("product", out var product))
                {
                    continue;
                }

                pageCount++;
                if (TryReadPlan(product, out var plan))
                {
                    plans.Add(plan);
                }
            }

            if (pageCount < PageSize)
            {
                break;
            }
        }

        return plans.OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<SubscriptionDetails> SubscribeAsync(string userEmail, string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userEmail))
        {
            throw new SubscriptionBadRequestException("An authenticated eShopOnWeb user is required.");
        }
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBadRequestException("A plan handle is required.");
        }

        var normalizedEmail = userEmail.Trim().ToUpperInvariant();
        var normalizedHandle = planHandle.Trim();
        var customerReference = CustomerReferencePrefix + normalizedEmail;
        var subscriptionReference = $"{SubscriptionReferencePrefix}{normalizedEmail}:{normalizedHandle}";

        // Serializes concurrent clicks within this process; Maxio's uniqueness_token
        // provides the second line of defense across processes/instances.
        var gate = Locks.GetOrAdd(subscriptionReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plan = await GetPlanAsync(normalizedHandle, cancellationToken);
            var customer = await FindOrCreateCustomerAsync(customerReference, userEmail.Trim(), cancellationToken);

            var existing = await FindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Subscription {Reference} already exists; returning it without creating another.",
                    subscriptionReference);
                existing.AlreadyExisting = true;
                return existing;
            }

            return await CreateSubscriptionAsync(plan, GetRequiredInt(customer, "id"), subscriptionReference, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userEmail,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userEmail))
        {
            throw new SubscriptionBadRequestException("An authenticated eShopOnWeb user is required.");
        }

        var customerReference = CustomerReferencePrefix + userEmail.Trim().ToUpperInvariant();
        var customer = await FindCustomerAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var customerId = GetRequiredInt(customer.Value, "id");
        var subscriptions = new List<SubscriptionDetails>();
        for (var page = 1; ; page++)
        {
            var path = $"customers/{customerId}/subscriptions.json?per_page={PageSize}&page={page}";
            var payload = await _client.GetAsync(path, cancellationToken);
            if (payload.ValueKind != JsonValueKind.Array)
            {
                throw new MaxioApiException(502, "Maxio returned an unexpected subscriptions response.");
            }

            var pageCount = 0;
            foreach (var wrapper in payload.EnumerateArray())
            {
                if (!wrapper.TryGetProperty("subscription", out var subscription))
                {
                    continue;
                }

                subscriptions.Add(MapSubscription(subscription, alreadyExisting: true));
                pageCount++;
            }

            if (pageCount < PageSize)
            {
                break;
            }
        }

        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt)
            .ToList();
    }

    private async Task<SubscriptionPlan> GetPlanAsync(string handle, CancellationToken cancellationToken)
    {
        var escapedHandle = Uri.EscapeDataString(handle);
        JsonElement product;
        try
        {
            product = await _client.GetAsync($"products/handle/{escapedHandle}.json", cancellationToken);
            if (!product.TryGetProperty("product", out product))
            {
                throw new MaxioApiException(502, "Maxio returned an unexpected product response.");
            }
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 404)
        {
            throw new SubscriptionBadRequestException($"The plan '{handle}' is not available.");
        }

        var familyHandle = string.Empty;
        if (product.TryGetProperty("product_family", out var family)
            && TryGetString(family, "handle", out var returnedFamilyHandle))
        {
            familyHandle = returnedFamilyHandle;
        }

        var isArchived = product.TryGetProperty("archived_at", out var archivedAt)
                         && archivedAt.ValueKind == JsonValueKind.String;

        if (!TryReadPlan(product, out var plan)
            || !string.Equals(plan.Handle, handle, StringComparison.OrdinalIgnoreCase)
            || isArchived
            || !string.Equals(familyHandle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
        {
            throw new SubscriptionBadRequestException($"The plan '{handle}' is not available.");
        }

        return plan;
    }

    private async Task<SubscriptionDetails> CreateSubscriptionAsync(SubscriptionPlan plan, int customerId,
        string subscriptionReference, CancellationToken cancellationToken)
    {
        // Deterministic but UUID-shaped token: two independent instances racing for
        // the same logical subscription get a 409 from Maxio rather than two bills.
        var tokenBytes = SHA256.HashData(Encoding.UTF8.GetBytes(subscriptionReference));
        var uniquenessToken = new Guid(tokenBytes.AsSpan(0, 16)).ToString();

        var request = new
        {
            subscription = new
            {
                product_handle = plan.Handle,
                customer_id = customerId,
                reference = subscriptionReference,
                payment_collection_method = CollectionMethod
            },
            uniqueness_token = uniquenessToken
        };

        try
        {
            var response = await _client.PostAsync("subscriptions.json", request, cancellationToken);
            if (!response.TryGetProperty("subscription", out var subscription))
            {
                throw new MaxioApiException(502, "Maxio returned an unexpected subscription response.");
            }
            return MapSubscription(subscription, alreadyExisting: false);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 409)
        {
            // 409 means the token was already submitted; it does not guarantee the
            // first attempt succeeded, so always read back before deciding.
            var existing = await WaitForSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                existing.AlreadyExisting = true;
                return existing;
            }

            _logger.LogWarning("Duplicate-prevention token was consumed without a matching subscription; retrying once.");
            var retry = await _client.PostAsync("subscriptions.json",
                new
                {
                    subscription = request.subscription,
                    uniqueness_token = Guid.NewGuid().ToString()
                },
                cancellationToken);
            if (!retry.TryGetProperty("subscription", out var subscription))
            {
                throw new MaxioApiException(502, "Maxio returned an unexpected subscription response.");
            }
            return MapSubscription(subscription, alreadyExisting: false);
        }
    }

    private async Task<SubscriptionDetails?> WaitForSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var existing = await FindSubscriptionAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }
            if (attempt < 4)
            {
                await Task.Delay(200, cancellationToken);
            }
        }
        return null;
    }

    private async Task<JsonElement?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.GetAsync(
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
            return response.TryGetProperty("customer", out var customer) ? customer.Clone() : null;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<JsonElement> FindOrCreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        var gate = Locks.GetOrAdd(reference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var existing = await FindCustomerAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing.Value;
            }

            var request = new
            {
                customer = new
                {
                    first_name = "eShopOnWeb",
                    last_name = "Customer",
                    email,
                    reference
                },
                uniqueness_token = Guid.NewGuid().ToString()
            };

            try
            {
                var response = await _client.PostAsync("customers.json", request, cancellationToken);
                if (!response.TryGetProperty("customer", out var customer))
                {
                    throw new MaxioApiException(502, "Maxio returned an unexpected customer response.");
                }
                _logger.LogInformation("Created Maxio customer for reference {Reference}.", reference);
                return customer.Clone();
            }
            catch (MaxioApiException exception) when (exception.StatusCode is 409 or 422)
            {
                // Another request may have created the customer between lookup and POST.
                var raced = await FindCustomerAsync(reference, cancellationToken);
                if (raced is not null)
                {
                    return raced.Value;
                }
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SubscriptionDetails?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.GetAsync(
                $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
            if (!response.TryGetProperty("subscription", out var subscription))
            {
                return null;
            }
            return MapSubscription(subscription, alreadyExisting: true);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 404)
        {
            return null;
        }
    }

    private static bool TryReadPlan(JsonElement product, out SubscriptionPlan plan)
    {
        plan = new SubscriptionPlan();
        var isArchived = product.ValueKind == JsonValueKind.Object
                         && product.TryGetProperty("archived_at", out var archivedAt)
                         && archivedAt.ValueKind == JsonValueKind.String;
        if (isArchived
            || product.ValueKind != JsonValueKind.Object
            || !TryGetString(product, "handle", out var handle)
            || !TryGetString(product, "name", out var name)
            || !TryGetInt(product, "price_in_cents", out var priceInCents)
            || !TryGetInt(product, "interval", out var interval)
            || !TryGetString(product, "interval_unit", out var intervalUnit))
        {
            return false;
        }

        plan = new SubscriptionPlan
        {
            ProductId = product.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                ? id.GetInt32()
                : 0,
            Handle = handle,
            Name = name,
            Description = TryGetString(product, "description", out var description) ? description : null,
            Price = priceInCents / 100m,
            BillingInterval = interval,
            IntervalUnit = intervalUnit
        };
        return true;
    }

    private static SubscriptionDetails MapSubscription(JsonElement subscription, bool alreadyExisting)
    {
        var planHandle = string.Empty;
        var planName = string.Empty;
        var catalogPrice = 0;
        if (subscription.TryGetProperty("product", out var product) && product.ValueKind == JsonValueKind.Object)
        {
            planHandle = TryGetString(product, "handle", out var handle) ? handle : string.Empty;
            planName = TryGetString(product, "name", out var name) ? name : string.Empty;
            catalogPrice = TryGetInt(product, "price_in_cents", out var price) ? price : 0;
        }

        var subscribedPrice = subscription.TryGetProperty("product_price_in_cents", out var subscribed)
                              && subscribed.ValueKind == JsonValueKind.Number
            ? subscribed.GetInt32()
            : catalogPrice;

        var nextBillingDate = TryGetDate(subscription, "next_assessment_at")
            ?? TryGetDate(subscription, "current_period_ends_at");

        var customerId = 0;
        var customerReference = string.Empty;
        if (subscription.TryGetProperty("customer", out var customer) && customer.ValueKind == JsonValueKind.Object)
        {
            customerId = TryGetInt(customer, "id", out var id) ? id : 0;
            customerReference = TryGetString(customer, "reference", out var reference) ? reference : string.Empty;
        }

        return new SubscriptionDetails
        {
            Id = GetRequiredInt(subscription, "id"),
            State = TryGetString(subscription, "state", out var state) ? state : string.Empty,
            PlanHandle = planHandle,
            PlanName = planName,
            Price = subscribedPrice / 100m,
            NextBillingDate = nextBillingDate,
            ActivatedAt = TryGetDate(subscription, "activated_at"),
            CreatedAt = TryGetDate(subscription, "created_at"),
            CustomerId = customerId,
            CustomerReference = customerReference,
            AlreadyExisting = alreadyExisting
        };
    }

    private static int GetRequiredInt(JsonElement element, string name) =>
        TryGetInt(element, name, out var value)
            ? value
            : throw new MaxioApiException(502, $"Maxio response is missing the numeric field '{name}'.");

    private static bool TryGetInt(JsonElement element, string name, out int value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property)
               && property.ValueKind == JsonValueKind.Number
               && property.TryGetInt32(out value);
    }

    private static bool TryGetString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        value = property.GetString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(value);
    }

    private static DateTimeOffset? TryGetDate(JsonElement element, string name)
    {
        if (!TryGetString(element, name, out var text)) return null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value)
            ? value
            : null;
    }
}
