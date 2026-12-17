using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioBillingClient : IMaxioBillingClient
{
    private const int PageSize = 200;
    private const int MaxPages = 100;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(
        HttpClient httpClient,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _settings.GetProductFamilyHandle();
        var familySegment = familyHandle.StartsWith("handle:", StringComparison.OrdinalIgnoreCase)
            ? $"handle:{Uri.EscapeDataString(familyHandle["handle:".Length..])}"
            : $"handle:{Uri.EscapeDataString(familyHandle)}";

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/{familySegment}/products.json?page={page}&per_page={PageSize}";
            var body = await SendForBodyAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            var envelopes = JsonSerializer.Deserialize<List<MaxioProductEnvelope>>(body, JsonOptions) ?? new List<MaxioProductEnvelope>();
            var pageProducts = envelopes
                .Select(envelope => envelope.Product)
                .Where(product => product is not null)
                .Select(product => product!)
                .Where(product => product.ArchivedAt is null)
                .ToList();

            products.AddRange(pageProducts);

            if (envelopes.Count < PageSize)
            {
                break;
            }
        }

        return products
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .GroupBy(product => product.Handle!, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Select(ToSubscriptionPlan)
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<MaxioCustomerInfo?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            var body = await SendForBodyAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            var envelope = JsonSerializer.Deserialize<MaxioCustomerEnvelope>(body, JsonOptions);
            return envelope?.Customer is null ? null : ToCustomerInfo(envelope.Customer);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioCustomerInfo> CreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Reference = customer.Reference
            }
        };

        var body = await SendForBodyAsync(HttpMethod.Post, "customers.json", request, cancellationToken).ConfigureAwait(false);
        var envelope = JsonSerializer.Deserialize<MaxioCustomerEnvelope>(body, JsonOptions);
        if (envelope?.Customer is null)
        {
            throw new InvalidOperationException("Maxio create customer response did not contain a customer.");
        }

        return ToCustomerInfo(envelope.Customer);
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var body = await SendForBodyAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
        var envelopes = JsonSerializer.Deserialize<List<MaxioSubscriptionEnvelope>>(body, JsonOptions) ?? new List<MaxioSubscriptionEnvelope>();
        return envelopes
            .Select(envelope => envelope.Subscription)
            .Where(subscription => subscription is not null)
            .Select(subscription => ToSubscriptionInfo(subscription!))
            .ToList();
    }

    public async Task<SubscriptionInfo?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            var body = await SendForBodyAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            var envelope = JsonSerializer.Deserialize<MaxioSubscriptionEnvelope>(body, JsonOptions);
            return envelope?.Subscription is null ? null : ToSubscriptionInfo(envelope.Subscription);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<SubscriptionInfo> CreateSubscriptionAsync(long customerId, string productHandle, string reference, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = "invoice"
            }
        };

        var body = await SendForBodyAsync(HttpMethod.Post, "subscriptions.json", request, cancellationToken).ConfigureAwait(false);
        var envelope = JsonSerializer.Deserialize<MaxioSubscriptionEnvelope>(body, JsonOptions);
        if (envelope?.Subscription is null)
        {
            throw new InvalidOperationException("Maxio create subscription response did not contain a subscription.");
        }

        return ToSubscriptionInfo(envelope.Subscription);
    }

    private async Task<string> SendForBodyAsync(HttpMethod method, string relativeUrl, object? payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, relativeUrl);
        if (payload is not null)
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errors = ParseErrors(body);
            _logger.LogWarning(
                "Maxio API {Method} {Path} failed with status {StatusCode}: {Errors}",
                method,
                request.RequestUri?.AbsolutePath,
                (int)response.StatusCode,
                string.Join("; ", errors));
            throw new MaxioApiException(response.StatusCode, errors, body, request.RequestUri?.AbsolutePath);
        }

        return body;
    }

    private static IReadOnlyList<string> ParseErrors(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errors))
            {
                var messages = new List<string>();
                FlattenErrors(errors, messages);
                if (messages.Count > 0)
                {
                    return messages;
                }
            }

            if (root.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(root.GetString()))
            {
                return new[] { root.GetString()! };
            }

            return new[] { body.Trim() };
        }
        catch (JsonException)
        {
            return new[] { body.Trim() };
        }
    }

    private static void FlattenErrors(JsonElement element, List<string> messages)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    FlattenErrors(item, messages);
                }
                break;
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    messages.Add(value);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in property.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                var itemMessage = item.GetString();
                                if (!string.IsNullOrWhiteSpace(itemMessage))
                                {
                                    messages.Add($"{property.Name}: {itemMessage}");
                                }
                            }
                            else
                            {
                                FlattenErrors(item, messages);
                            }
                        }
                    }
                    else if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var propertyMessage = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(propertyMessage))
                        {
                            messages.Add($"{property.Name}: {propertyMessage}");
                        }
                    }
                    else
                    {
                        FlattenErrors(property.Value, messages);
                    }
                }
                break;
            default:
                messages.Add(element.ToString());
                break;
        }
    }

    private static SubscriptionPlan ToSubscriptionPlan(MaxioProduct product)
    {
        return new SubscriptionPlan(
            product.Handle ?? string.Empty,
            product.Name ?? product.Handle ?? string.Empty,
            product.Description,
            product.PriceInCents,
            product.PriceInCents / 100m,
            product.Interval,
            product.IntervalUnit ?? string.Empty,
            product.ProductPricePointHandle);
    }

    private static SubscriptionInfo ToSubscriptionInfo(MaxioSubscription subscription)
    {
        return new SubscriptionInfo(
            subscription.Id,
            subscription.Reference,
            subscription.State ?? string.Empty,
            subscription.Product?.Handle ?? string.Empty,
            subscription.Product?.Name,
            subscription.PriceInCents,
            subscription.PriceInCents / 100m,
            subscription.Product?.Interval ?? 0,
            subscription.Product?.IntervalUnit ?? string.Empty,
            subscription.NextAssessmentAt,
            subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt,
            subscription.ActivatedAt,
            subscription.CanceledAt,
            subscription.Customer?.Id,
            subscription.PaymentCollectionMethod);
    }

    private static MaxioCustomerInfo ToCustomerInfo(MaxioCustomer customer)
    {
        return new MaxioCustomerInfo(
            customer.Id,
            customer.Reference,
            customer.Email,
            customer.FirstName,
            customer.LastName);
    }
}
