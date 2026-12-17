using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, MaxioOptions options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;

        var baseUrl = options.ResolveBaseUrl();
        _httpClient.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
        var apiKey = options.RequireApiKey();
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-MaxioIntegration/1.0");
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(
        string productFamilyHandle,
        CancellationToken cancellationToken = default)
    {
        var families = await GetAsync<List<MaxioProductFamilyEnvelope>>("product_families.json?per_page=200", cancellationToken);
        var family = families
            .Select(item => item.ProductFamily)
            .FirstOrDefault(item => item is not null &&
                string.Equals(item.Handle, productFamilyHandle, StringComparison.OrdinalIgnoreCase));

        if (family is null)
        {
            throw new MaxioConfigurationException(
                $"Maxio product family '{productFamilyHandle}' was not found on the configured site.");
        }

        var products = await GetAsync<List<MaxioProductEnvelope>>(
            $"product_families/{family.Id}/products.json?per_page=200",
            cancellationToken);

        return products
            .Select(item => item.Product)
            .Where(product => product is not null &&
                product.ArchivedAt is null &&
                !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => new SubscriptionPlan
            {
                Id = product!.Id,
                Handle = product.Handle!.Trim(),
                Name = product.Name ?? product.Handle!.Trim(),
                Description = product.Description,
                PriceInCents = product.PriceInCents,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit ?? string.Empty,
                RequireCreditCard = product.RequireCreditCard,
                Taxable = product.Taxable,
                DefaultPricePointId = product.DefaultProductPricePointId
            })
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var requestUri = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(HttpMethod.Get, requestUri, payload: null, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var envelope = await DeserializeAsync<MaxioApiCustomerEnvelope>(response, cancellationToken);
        return envelope?.Customer is null ? null : MapCustomer(envelope.Customer);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCustomerRequest request,
        CancellationToken cancellationToken = default)
    {
        var payload = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomerBody
            {
                FirstName = request.FirstName,
                LastName = request.LastName,
                Email = request.Email,
                Reference = request.Reference,
                Organization = request.Organization
            }
        };

        using var response = await SendAsync(HttpMethod.Post, "customers.json", payload, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var envelope = await DeserializeAsync<MaxioApiCustomerEnvelope>(response, cancellationToken);
        if (envelope?.Customer is null)
        {
            throw new MaxioApiException((int)response.StatusCode, "Maxio returned an empty customer response.");
        }

        return MapCustomer(envelope.Customer);
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        var subscriptions = await GetAsync<List<MaxioSubscriptionEnvelope>>(
            $"subscriptions.json?customer_id={customerId}&per_page=200",
            cancellationToken);

        return subscriptions
            .Select(item => item.Subscription)
            .Where(subscription => subscription is not null)
            .Select(subscription => MapSubscription(subscription!))
            .ToList();
    }

    public async Task<SubscriptionDetails> CreateSubscriptionAsync(
        MaxioSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        var payload = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscriptionBody
            {
                ProductHandle = request.ProductHandle,
                CustomerId = request.CustomerId,
                Reference = request.Reference,
                PaymentCollectionMethod = "remittance"
            }
        };

        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", payload, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var envelope = await DeserializeAsync<MaxioSubscriptionEnvelope>(response, cancellationToken);
        if (envelope?.Subscription is null)
        {
            throw new MaxioApiException((int)response.StatusCode, "Maxio returned an empty subscription response.");
        }

        return MapSubscription(envelope.Subscription);
    }

    private async Task<T> GetAsync<T>(string requestUri, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, requestUri, payload: null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var result = await DeserializeAsync<T>(response, cancellationToken);
        if (result is null)
        {
            throw new MaxioApiException((int)response.StatusCode, "Maxio returned an empty response.");
        }

        return result;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string requestUri,
        object? payload,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, requestUri);
        if (payload is not null)
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        var response = await _httpClient.SendAsync(request, cancellationToken);
        _logger.LogDebug("Maxio {Method} {RequestUri} returned {StatusCode}", method, requestUri, (int)response.StatusCode);
        return response;
    }

    private static async Task<T?> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(content, JsonOptions);
    }

    private static async Task<MaxioApiException> CreateApiExceptionAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                var errorResponse = JsonSerializer.Deserialize<MaxioErrorResponse>(content, JsonOptions);
                if (errorResponse?.Errors is { Count: > 0 })
                {
                    errors.AddRange(errorResponse.Errors.Where(error => !string.IsNullOrWhiteSpace(error)));
                }
            }
            catch (JsonException)
            {
            }
        }

        var statusCode = (int)response.StatusCode;
        var message = errors.Count > 0
            ? $"Maxio API request failed ({statusCode}): {string.Join("; ", errors)}"
            : $"Maxio API request failed ({statusCode}): {response.ReasonPhrase}";

        return new MaxioApiException(statusCode, message, errors);
    }

    private static MaxioCustomer MapCustomer(MaxioApiCustomer customer)
    {
        return new MaxioCustomer
        {
            Id = customer.Id,
            Reference = customer.Reference,
            Email = customer.Email
        };
    }

    private static SubscriptionDetails MapSubscription(MaxioSubscription subscription)
    {
        return new SubscriptionDetails
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? 0,
            ProductHandle = subscription.Product?.Handle ?? string.Empty,
            ProductName = subscription.Product?.Name ?? subscription.Product?.Handle ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents,
            Currency = subscription.Currency,
            State = subscription.State ?? string.Empty,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            Reference = subscription.Reference,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt
        };
    }
}
