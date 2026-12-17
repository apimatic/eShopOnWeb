using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;

        _httpClient.DefaultRequestHeaders.Accept.Clear();
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(_options.Value.ApiKey))
        {
            var credential = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.Value.ApiKey}:x"));
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credential);
        }
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var familyHandle = _options.Value.ProductFamilyHandle.Trim();
        var familyPathSegment = Uri.EscapeDataString($"handle:{familyHandle}");
        var path = $"product_families/{familyPathSegment}/products.json";

        using var response = await _httpClient.GetAsync(path, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateExceptionAsync(response, "list subscription plans", cancellationToken);
        }

        var products = await ReadJsonAsync<List<MaxioProductResponse>>(response, cancellationToken) ?? new List<MaxioProductResponse>();

        return products
            .Select(item => item.Product)
            .Where(product => product is not null && product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => new SubscriptionPlan
            {
                Id = product!.Id,
                Handle = product.Handle!,
                Name = product.Name ?? product.Handle!,
                Description = product.Description,
                PriceInCents = product.PriceInCents,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit ?? string.Empty,
                RequiresPaymentMethod = product.RequireCreditCard,
                IsArchived = product.ArchivedAt is not null
            })
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeOutcome> SubscribeAsync(
        SubscriberIdentity subscriber,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionValidationException("A subscription plan handle is required.");
        }

        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new SubscriptionValidationException($"Subscription plan '{planHandle}' was not found.");
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new SubscriptionValidationException(
                $"Subscription plan '{plan.Handle}' requires a payment method, which is not supported by this flow.");
        }

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptionReference = BuildSubscriptionReference(subscriber, plan.Handle);

        var existingSubscription = await FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existingSubscription is not null)
        {
            existingSubscription = await WaitForSettledSubscriptionAsync(existingSubscription, cancellationToken);
            return new SubscribeOutcome(MapSubscription(existingSubscription), true);
        }

        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = plan.Handle,
                CustomerId = customer.Id,
                Reference = subscriptionReference,
                PaymentCollectionMethod = "remittance"
            }
        };

        using var response = await PostJsonAsync("subscriptions.json", request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            var body = await ReadJsonAsync<MaxioSubscriptionResponse>(response, cancellationToken);
            if (body?.Subscription is null)
            {
                throw new MaxioBillingException((int)HttpStatusCode.BadGateway, "Maxio returned an empty subscription response.");
            }

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for user {UserId} on plan {PlanHandle}.",
                body.Subscription.Id,
                subscriber.UserId,
                plan.Handle);

            return new SubscribeOutcome(MapSubscription(body.Subscription), false);
        }

        var exception = await CreateExceptionAsync(response, "create subscription", cancellationToken);

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var racedSubscription = await FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (racedSubscription is not null)
            {
                racedSubscription = await WaitForSettledSubscriptionAsync(racedSubscription, cancellationToken);
                return new SubscribeOutcome(MapSubscription(racedSubscription), true);
            }
        }

        throw exception;
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(
        SubscriberIdentity subscriber,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var customer = await FindCustomerByReferenceAsync(BuildCustomerReference(subscriber), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        using var response = await _httpClient.GetAsync($"customers/{customer.Id}/subscriptions.json", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateExceptionAsync(response, "list customer subscriptions", cancellationToken);
        }

        var subscriptions = await ReadJsonAsync<List<MaxioSubscriptionResponse>>(response, cancellationToken)
            ?? new List<MaxioSubscriptionResponse>();

        return subscriptions
            .Select(item => item.Subscription)
            .Where(subscription => subscription is not null)
            .Select(subscription => MapSubscription(subscription!))
            .OrderByDescending(subscription => subscription.CreatedAt)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriberIdentity subscriber, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(subscriber);
        var existing = await FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = BuildCustomerName(subscriber);
        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                FirstName = firstName,
                LastName = lastName,
                Email = string.IsNullOrWhiteSpace(subscriber.Email) ? subscriber.UserName : subscriber.Email,
                Reference = reference
            }
        };

        using var response = await PostJsonAsync("customers.json", request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            var body = await ReadJsonAsync<MaxioCustomerResponse>(response, cancellationToken);
            if (body?.Customer is null)
            {
                throw new MaxioBillingException((int)HttpStatusCode.BadGateway, "Maxio returned an empty customer response.");
            }

            _logger.LogInformation(
                "Created Maxio customer {CustomerId} for user {UserId}.",
                body.Customer.Id,
                subscriber.UserId);

            return body.Customer;
        }

        var exception = await CreateExceptionAsync(response, "create customer", cancellationToken);

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var racedCustomer = await FindCustomerByReferenceAsync(reference, cancellationToken);
            if (racedCustomer is not null)
            {
                return racedCustomer;
            }
        }

        throw exception;
    }

    private async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await _httpClient.GetAsync(path, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateExceptionAsync(response, "lookup customer", cancellationToken);
        }

        var body = await ReadJsonAsync<MaxioCustomerResponse>(response, cancellationToken);
        return body?.Customer;
    }

    private async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await _httpClient.GetAsync(path, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateExceptionAsync(response, "lookup subscription", cancellationToken);
        }

        var body = await ReadJsonAsync<MaxioSubscriptionResponse>(response, cancellationToken);
        return body?.Subscription;
    }

    private async Task<HttpResponseMessage> PostJsonAsync<T>(string path, T payload, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _httpClient.PostAsync(path, content, cancellationToken);
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(content, JsonOptions);
    }

    private async Task<MaxioBillingException> CreateExceptionAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = ExtractErrors(body);
        var statusCode = (int)response.StatusCode;

        var message = errors.Count > 0
            ? $"Maxio API failed to {operation}: {string.Join(" ", errors)}"
            : $"Maxio API failed to {operation} with status {statusCode}.";

        _logger.LogWarning(
            "Maxio API {Operation} failed with status {StatusCode}: {Errors}",
            operation,
            statusCode,
            string.Join("; ", errors));

        return new MaxioBillingException(statusCode, message, errors);
    }

    private static IReadOnlyList<string> ExtractErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var errors = new List<string>();

            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                CollectErrors(errorsElement, errors);
            }

            return errors;
        }
        catch (JsonException)
        {
            return new[] { body.Trim() };
        }
    }

    private static void CollectErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    errors.Add(value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrors(item, errors);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        errors.Add($"{property.Name}: {property.Value.GetString()}");
                    }
                    else
                    {
                        CollectErrors(property.Value, errors);
                    }
                }
                break;
        }
    }

    private static BillingSubscription MapSubscription(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        var nextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;

        return new BillingSubscription
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            CustomerId = subscription.Customer?.Id ?? 0,
            PlanHandle = product?.Handle ?? string.Empty,
            PlanName = product?.Name ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit ?? string.Empty,
            State = subscription.State ?? string.Empty,
            NextBillingDate = nextBillingDate,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CreatedAt = subscription.CreatedAt
        };
    }

    private async Task<MaxioSubscription> WaitForSettledSubscriptionAsync(
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        var current = subscription;
        for (var attempt = 0;
             attempt < 10
             && (string.Equals(current.State, "pending", StringComparison.OrdinalIgnoreCase) || current.NextAssessmentAt is null);
             attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            var refreshed = await FindSubscriptionByReferenceAsync(current.Reference ?? string.Empty, cancellationToken);
            if (refreshed is null)
            {
                break;
            }

            current = refreshed;
        }

        return current;
    }

    private static string BuildUserKey(SubscriberIdentity subscriber)
    {
        return !string.IsNullOrWhiteSpace(subscriber.UserName)
            ? subscriber.UserName.Trim().ToLowerInvariant()
            : subscriber.UserId;
    }

    private static string BuildCustomerReference(SubscriberIdentity subscriber) => $"eshop:{BuildUserKey(subscriber)}";

    private static string BuildSubscriptionReference(SubscriberIdentity subscriber, string planHandle)
    {
        var reference = $"eshop:{BuildUserKey(subscriber)}:{planHandle}";
        if (reference.Length <= 255)
        {
            return reference;
        }

        return $"eshop:{BuildUserKey(subscriber)}:{planHandle[..Math.Min(planHandle.Length, 200)]}";
    }

    private static (string FirstName, string LastName) BuildCustomerName(SubscriberIdentity subscriber)
    {
        var source = !string.IsNullOrWhiteSpace(subscriber.Email) ? subscriber.Email : subscriber.UserName;
        var localPart = source?.Split('@')[0] ?? "customer";
        var parts = localPart.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]) ? parts[0] : "eShop";
        var lastName = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[^1]) ? parts[^1] : "Customer";

        return (Truncate(firstName, 50), Truncate(lastName, 50));
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private void EnsureConfigured()
    {
        var options = _options.Value;

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new BillingConfigurationException("Maxio:ApiKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            throw new BillingConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        _ = options.GetBaseUri();
    }
}
