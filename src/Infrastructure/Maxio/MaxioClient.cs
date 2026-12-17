using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient : IMaxioClient
{
    private const int ProductPageSize = 200;
    private const string BasicAuthPassword = "x";

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetProductsForFamilyAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var plans = new List<SubscriptionPlan>();
        var page = 1;

        while (true)
        {
            var relativePath = $"product_families/handle:{Uri.EscapeDataString(familyHandle.Trim())}/products.json" +
                               $"?page={page}&per_page={ProductPageSize}&include_archived=false";

            using var request = CreateRequest(HttpMethod.Get, relativePath);
            var products = await SendAsync<List<ProductResponse>>(request, cancellationToken)
                ?? new List<ProductResponse>();

            foreach (var product in products.Select(item => item.Product).Where(product => product is not null))
            {
                if (product.ArchivedAt.HasValue || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Id,
                    product.Handle!,
                    string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name!,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    string.IsNullOrWhiteSpace(product.IntervalUnit) ? "month" : product.IntervalUnit!,
                    product.ProductPricePointId ?? product.DefaultProductPricePointId));
            }

            if (products.Count < ProductPageSize)
            {
                break;
            }

            page++;
        }

        return plans
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<int?> FindCustomerIdByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Customer reference is required.", nameof(reference));
        }

        var relativePath = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var request = CreateRequest(HttpMethod.Get, relativePath);
        var response = await SendAsync<CustomerResponse>(request, cancellationToken, allowNotFound: true);

        if (response?.Customer is null || response.Customer.Id <= 0)
        {
            return null;
        }

        return response.Customer.Id;
    }

    public async Task<int> CreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var body = new CreateCustomerRequest
        {
            Customer = new CreateCustomerModel
            {
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Reference = customer.Reference,
                Organization = "eShopOnWeb"
            }
        };

        using var request = CreateRequest(HttpMethod.Post, "customers.json", body);
        var response = await SendAsync<CustomerResponse>(request, cancellationToken);

        if (response?.Customer is null || response.Customer.Id <= 0)
        {
            throw new MaxioApiException(502, "Maxio did not return a customer id when creating the customer.");
        }

        return response.Customer.Id;
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsForCustomerAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Get, $"customers/{customerId}/subscriptions.json");
        var subscriptions = await SendAsync<List<SubscriptionResponse>>(request, cancellationToken)
            ?? new List<SubscriptionResponse>();

        return subscriptions
            .Select(item => item.Subscription)
            .Where(subscription => subscription is not null)
            .Select(subscription => MapSubscription(subscription!, customerId))
            .ToList();
    }

    public async Task<SubscriptionInfo> CreateSubscriptionAsync(
        int customerId,
        string productHandle,
        string reference,
        CancellationToken cancellationToken = default)
    {
        var body = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscriptionModel
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = "remittance"
            }
        };

        using var request = CreateRequest(HttpMethod.Post, "subscriptions.json", body);
        var response = await SendAsync<SubscriptionResponse>(request, cancellationToken);

        if (response?.Subscription is null || response.Subscription.Id <= 0)
        {
            throw new MaxioApiException(502, "Maxio did not return a subscription when creating the subscription.");
        }

        return MapSubscription(response.Subscription, customerId);
    }

    private static SubscriptionInfo MapSubscription(SubscriptionModel subscription, int fallbackCustomerId)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents > 0
            ? subscription.ProductPriceInCents
            : product?.PriceInCents ?? 0;

        return new SubscriptionInfo(
            subscription.Id,
            subscription.Customer?.Id ?? fallbackCustomerId,
            product?.Handle ?? string.Empty,
            product?.Name ?? product?.Handle ?? string.Empty,
            priceInCents,
            product?.Interval ?? 0,
            product?.IntervalUnit ?? string.Empty,
            subscription.State ?? string.Empty,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt,
            subscription.Reference,
            subscription.Currency,
            subscription.ProductPricePointId ?? product?.ProductPricePointId);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath, object? body = null)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey is not configured.");
        }

        var baseUrl = _options.ResolveBaseUrl();
        var requestUri = $"{baseUrl.TrimEnd('/')}/{relativePath.TrimStart('/')}";
        var request = new HttpRequestMessage(method, requestUri);

        var credentials = Convert.ToBase64String(
            Encoding.ASCII.GetBytes($"{_options.ApiKey.Trim()}:{BasicAuthPassword}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, _jsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private async Task<T?> SendAsync<T>(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        HttpResponseMessage response;

        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException(504, "The request to Maxio timed out.", innerException: exception);
        }
        catch (HttpRequestException exception)
        {
            throw new MaxioApiException(502, $"The request to Maxio failed: {exception.Message}", innerException: exception);
        }

        using (response)
        {
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return default;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (message, errors) = ParseError(content, response.StatusCode);
                throw new MaxioApiException((int)response.StatusCode, message, errors);
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return default;
            }

            try
            {
                return JsonSerializer.Deserialize<T>(content, _jsonOptions);
            }
            catch (JsonException exception)
            {
                throw new MaxioApiException(
                    (int)response.StatusCode,
                    "Maxio returned a response that could not be parsed.",
                    innerException: exception);
            }
        }
    }

    private static (string Message, List<string> Errors) ParseError(string content, HttpStatusCode statusCode)
    {
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                using var document = JsonDocument.Parse(content);
                var root = document.RootElement;

                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("errors", out var errorElement))
                    {
                        CollectErrors(errorElement, errors);
                    }

                    if (root.TryGetProperty("error", out var singleError) &&
                        singleError.ValueKind == JsonValueKind.String)
                    {
                        var value = singleError.GetString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            errors.Insert(0, value!);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                var trimmed = content.Trim();
                if (trimmed.Length > 500)
                {
                    trimmed = trimmed.Substring(0, 500);
                }

                if (!string.IsNullOrWhiteSpace(trimmed))
                {
                    errors.Add(trimmed);
                }
            }
        }

        var message = errors.Count > 0
            ? string.Join("; ", errors)
            : $"Maxio API returned {(int)statusCode} ({statusCode}).";

        return (message, errors);
    }

    private static void CollectErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    errors.Add(value!);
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
                    CollectErrors(property.Value, errors);
                }
                break;
        }
    }
}
