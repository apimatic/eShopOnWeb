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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public interface IMaxioApiClient
{
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(CancellationToken cancellationToken = default);
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionEnvelope envelope, CancellationToken cancellationToken = default);
}

public sealed class MaxioApiClient : IMaxioApiClient
{
    private const int MaxAttempts = 3;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
        if (result.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(result, "lookup customer");
        var response = Deserialize<MaxioCustomerResponse>(result.Body, "lookup customer");
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default)
    {
        var envelope = new MaxioCreateCustomerEnvelope
        {
            Customer = customer,
            UniquenessToken = $"eshop-customer-{Guid.NewGuid():N}"
        };

        var result = await SendAsync(HttpMethod.Post, "customers.json", envelope, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result, "create customer");
        var response = Deserialize<MaxioCustomerResponse>(result.Body, "create customer");
        return response?.Customer ?? throw new MaxioApiException(result.StatusCode, "Maxio returned an empty customer response.", result.Body);
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(CancellationToken cancellationToken = default)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle);
        var products = new List<MaxioProduct>();
        const int perPage = 200;

        for (var page = 1; page <= 50; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={perPage}&include_archived=false";
            var result = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(result, "list products for product family");

            var items = DeserializeList<MaxioProductResponseItem>(result.Body, "list products for product family");
            products.AddRange(items.Where(i => i.Product is not null).Select(i => i.Product!));
            if (items.Count < perPage)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
        if (result.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(result, "lookup subscription");
        var response = Deserialize<MaxioSubscriptionResponse>(result.Body, "lookup subscription");
        return response?.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var result = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result, "list customer subscriptions");
        var items = DeserializeList<MaxioSubscriptionResponse>(result.Body, "list customer subscriptions");
        return items.Where(i => i.Subscription is not null).Select(i => i.Subscription!).ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionEnvelope envelope, CancellationToken cancellationToken = default)
    {
        var result = await SendAsync(HttpMethod.Post, "subscriptions.json", envelope, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result, "create subscription");
        var response = Deserialize<MaxioSubscriptionResponse>(result.Body, "create subscription");
        return response?.Subscription ?? throw new MaxioApiException(result.StatusCode, "Maxio returned an empty subscription response.", result.Body);
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> SendAsync(
        HttpMethod method,
        string relativePath,
        object? body,
        CancellationToken cancellationToken)
    {
        _options.EnsureConfigured();
        var baseAddress = new Uri(_options.ResolveBaseUrl(), UriKind.Absolute);
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X"));
        var authorization = new AuthenticationHeaderValue("Basic", credentials);

        Exception? lastException = null;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(method, new Uri(baseAddress, relativePath));
                request.Headers.Authorization = authorization;
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                if (body is not null)
                {
                    var json = JsonSerializer.Serialize(body, JsonOptions);
                    request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                }

                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var responseBody = response.Content is null
                    ? string.Empty
                    : await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                if (IsTransient(response.StatusCode) && attempt < MaxAttempts)
                {
                    await DelayBeforeRetryAsync(response, attempt, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return (response.StatusCode, responseBody);
            }
            catch (HttpRequestException ex) when (attempt < MaxAttempts)
            {
                lastException = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested && attempt < MaxAttempts)
            {
                lastException = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new MaxioApiException(
            HttpStatusCode.ServiceUnavailable,
            $"Unable to reach Maxio: {lastException?.Message ?? "request failed"}");
    }

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        return statusCode == HttpStatusCode.TooManyRequests ||
               statusCode == HttpStatusCode.InternalServerError ||
               statusCode == HttpStatusCode.BadGateway ||
               statusCode == HttpStatusCode.ServiceUnavailable ||
               statusCode == HttpStatusCode.GatewayTimeout;
    }

    private static async Task DelayBeforeRetryAsync(
        HttpResponseMessage response,
        int attempt,
        CancellationToken cancellationToken)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            await Task.Delay(delta, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (retryAfter?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureSuccess((HttpStatusCode StatusCode, string Body) result, string operation)
    {
        var code = (int)result.StatusCode;
        if (code >= 200 && code < 300)
        {
            return;
        }

        var message = $"Maxio {operation} failed with HTTP {code}.";
        if (!string.IsNullOrWhiteSpace(result.Body))
        {
            var snippet = result.Body.Length > 1000 ? result.Body[..1000] : result.Body;
            message = $"{message} {snippet}";
        }

        throw new MaxioApiException(result.StatusCode, message, result.Body);
    }

    private static T? Deserialize<T>(string body, string operation)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(
                HttpStatusCode.BadGateway,
                $"Unable to parse Maxio response for {operation}: {ex.Message}",
                body);
        }
    }

    private static List<T> DeserializeList<T>(string body, string operation)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return new List<T>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                return JsonSerializer.Deserialize<List<T>>(body, JsonOptions) ?? new List<T>();
            }

            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("items", out var itemsElement) &&
                itemsElement.ValueKind == JsonValueKind.Array)
            {
                return JsonSerializer.Deserialize<List<T>>(itemsElement.GetRawText(), JsonOptions) ?? new List<T>();
            }

            return new List<T>();
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(
                HttpStatusCode.BadGateway,
                $"Unable to parse Maxio response for {operation}: {ex.Message}",
                body);
        }
    }
}

