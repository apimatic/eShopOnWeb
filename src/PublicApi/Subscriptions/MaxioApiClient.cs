using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioApiClient : IMaxioApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;

    public MaxioApiClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
        ApiBaseUrl = httpClient.BaseAddress!.ToString().TrimEnd('/');
    }

    public string ApiBaseUrl { get; }

    public Task<IReadOnlyList<MaxioProductFamilyEnvelope>> ListProductFamiliesAsync(CancellationToken cancellationToken) =>
        SendAsync<IReadOnlyList<MaxioProductFamilyEnvelope>>(HttpMethod.Get, "product_families.json", null, cancellationToken);

    public Task<IReadOnlyList<MaxioProductEnvelope>> ListProductsForFamilyAsync(int familyId, int page, int perPage, CancellationToken cancellationToken) =>
        SendAsync<IReadOnlyList<MaxioProductEnvelope>>(HttpMethod.Get,
            $"product_families/{familyId}/products.json?page={page}&per_page={perPage}", null, cancellationToken);

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendForResponseAsync(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        using (response)
        {
            await EnsureSuccessAsync(response, cancellationToken);
            var envelope = await ReadContentAsync<MaxioCustomerEnvelope>(response, cancellationToken);
            return envelope?.Customer;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json",
            new MaxioCreateCustomerRequest { Customer = customer }, cancellationToken);
        return envelope.Customer ?? throw new MaxioApiException(HttpStatusCode.BadGateway);
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendForResponseAsync(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        using (response)
        {
            await EnsureSuccessAsync(response, cancellationToken);
            var envelope = await ReadContentAsync<MaxioSubscriptionEnvelope>(response, cancellationToken);
            return envelope?.Subscription;
        }
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json",
            new MaxioCreateSubscriptionRequest { Subscription = subscription }, cancellationToken);
        return envelope.Subscription ?? throw new MaxioApiException(HttpStatusCode.BadGateway);
    }

    public Task<IReadOnlyList<MaxioSubscriptionEnvelope>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
        SendAsync<IReadOnlyList<MaxioSubscriptionEnvelope>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", null, cancellationToken);

    private async Task<T> SendAsync<T>(HttpMethod method, string relativeUri, object? body, CancellationToken cancellationToken)
    {
        using var response = await SendForResponseAsync(method, relativeUri, body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadContentAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendForResponseAsync(HttpMethod method, string relativeUri, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, relativeUri);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException(HttpStatusCode.GatewayTimeout);
        }
    }

    private static async Task<T> ReadContentAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var value = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
            return value ?? throw new MaxioApiException(HttpStatusCode.BadGateway);
        }
        catch (JsonException)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new MaxioApiException(response.StatusCode, GetErrorSummary(body));
        }
    }

    private static string? GetErrorSummary(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return null;
            }

            var messages = new List<string>();
            if (errors.ValueKind == JsonValueKind.Array)
            {
                messages.AddRange(errors.EnumerateArray()
                    .Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString()!));
            }
            else if (errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var error in errors.EnumerateObject())
                {
                    if (error.Value.ValueKind == JsonValueKind.String)
                    {
                        messages.Add($"{error.Name}: {error.Value.GetString()}");
                    }
                    else if (error.Value.ValueKind == JsonValueKind.Array)
                    {
                        messages.AddRange(error.Value.EnumerateArray()
                            .Where(value => value.ValueKind == JsonValueKind.String)
                            .Select(value => $"{error.Name}: {value.GetString()}"));
                    }
                }
            }

            return messages.Count == 0 ? null : string.Join("; ", messages);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
