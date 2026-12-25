using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioApiClient : IMaxioApiClient
{
    private const int ProductsPerPage = 200;
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey must be configured to use subscription billing.");
        }
        if (string.IsNullOrWhiteSpace(settings.BaseUrl) && string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain must be configured when Maxio:BaseUrl is not set.");
        }

        _httpClient = httpClient;
        _httpClient.BaseAddress = settings.CreateBaseAddress();
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public async Task<IReadOnlyList<MaxioProductResponse>> GetProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        var path = $"product_families/{Uri.EscapeDataString("handle:" + familyHandle)}/products.json";
        var products = new List<MaxioProductResponse>();
        for (var page = 1; ; page++)
        {
            var pagedPath = $"{path}?page={page}&per_page={ProductsPerPage}";
            var pageProducts = await SendAsync<List<MaxioProductResponse>>(
                HttpMethod.Get,
                pagedPath,
                null,
                "listProductsForProductFamily",
                cancellationToken).ConfigureAwait(false);
            products.AddRange(pageProducts);
            if (pageProducts.Count < ProductsPerPage)
            {
                return products;
            }
        }
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, null, "readCustomerByReference", cancellationToken, allowNotFound: true)
            .ConfigureAwait(false);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerAttributes customer, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(
            HttpMethod.Post,
            "customers.json",
            new MaxioCustomerRequest { Customer = customer },
            "createCustomer",
            cancellationToken).ConfigureAwait(false);

        return response.Customer ?? throw new JsonException("Maxio returned no customer in its create response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var responses = await SendAsync<List<MaxioSubscriptionResponse>>(
            HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json",
            null,
            "listCustomerSubscriptions",
            cancellationToken).ConfigureAwait(false);

        var subscriptions = new List<MaxioSubscription>(responses.Count);
        foreach (var response in responses)
        {
            if (response.Subscription is not null)
            {
                subscriptions.Add(response.Subscription);
            }
        }

        return subscriptions;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, int customerId, string reference, CancellationToken cancellationToken)
    {
        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioSubscriptionAttributes
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = "remittance"
            }
        };

        var response = await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Post,
            "subscriptions.json",
            request,
            "createSubscription",
            cancellationToken).ConfigureAwait(false);

        return response.Subscription ?? throw new JsonException("Maxio returned no subscription in its create response.");
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? requestBody,
        string operation,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, path);
        if (requestBody is not null)
        {
            request.Content = JsonContent.Create(requestBody, options: SerializerOptions);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default!;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errors = await ReadErrorsAsync(response, cancellationToken).ConfigureAwait(false);
            throw new MaxioApiException(operation, (int)response.StatusCode, errors);
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var result = await JsonSerializer.DeserializeAsync<T>(responseStream, SerializerOptions, cancellationToken).ConfigureAwait(false);
        return result ?? throw new JsonException($"Maxio returned an empty response for '{operation}'.");
    }

    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength == 0)
        {
            return Array.Empty<string>();
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(responseStream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("errors", out var errors))
        {
            return Array.Empty<string>();
        }

        var messages = new List<string>();
        if (errors.ValueKind == JsonValueKind.Array)
        {
            foreach (var error in errors.EnumerateArray())
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    messages.Add(error.GetString()!);
                }
            }
        }
        else if (errors.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in errors.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    messages.Add($"{property.Name}: {property.Value.GetString()}");
                }
                else if (property.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var error in property.Value.EnumerateArray())
                    {
                        if (error.ValueKind == JsonValueKind.String)
                        {
                            messages.Add($"{property.Name}: {error.GetString()}");
                        }
                    }
                }
            }
        }

        return messages;
    }
}
