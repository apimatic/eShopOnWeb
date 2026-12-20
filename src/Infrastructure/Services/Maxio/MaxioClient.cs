using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

public sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 200;
    private const int MaxProductPages = 50;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<MaxioProductFamily?> GetProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken = default)
    {
        var envelopes = await GetAsync<List<MaxioProductFamilyEnvelope>>("product_families.json", cancellationToken);
        return envelopes?
            .Select(e => e.ProductFamily)
            .FirstOrDefault(f => string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var path = string.Create(CultureInfo.InvariantCulture,
                $"products.json?include_archived=false&per_page={PageSize}&page={page}");
            var batch = await GetAsync<List<MaxioProductEnvelope>>(path, cancellationToken);
            if (batch is null || batch.Count == 0)
            {
                break;
            }

            products.AddRange(batch.Select(e => e.Product));
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetAsync<MaxioCustomerEnvelope>(path, cancellationToken);
        return envelope?.Customer;
    }

    public Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default)
        => PostAsync<MaxioCustomerEnvelope, MaxioCustomer>("customers.json", request, e => e.Customer, cancellationToken);

    public async Task<MaxioSubscription?> GetSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetAsync<MaxioSubscriptionEnvelope>(path, cancellationToken);
        return envelope?.Subscription;
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default)
        => PostAsync<MaxioSubscriptionEnvelope, MaxioSubscription>("subscriptions.json", request, e => e.Subscription, cancellationToken);

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var path = string.Create(CultureInfo.InvariantCulture, $"customers/{customerId}/subscriptions.json");
        var subscriptions = await GetAsync<List<MaxioSubscriptionEnvelope>>(path, cancellationToken);
        return subscriptions?.Select(e => e.Subscription).ToList() ?? new List<MaxioSubscription>();
    }

    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(
            await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
            JsonOptions,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResult> PostAsync<TEnvelope, TResult>(
        string path,
        object payload,
        Func<TEnvelope, TResult> unwrap,
        CancellationToken cancellationToken) where TEnvelope : class
    {
        using var content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);

        await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);
        var envelope = await JsonSerializer.DeserializeAsync<TEnvelope>(
            await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
            JsonOptions,
            cancellationToken).ConfigureAwait(false);

        return envelope is null
            ? throw new MaxioApiException(response.StatusCode, path, new[] { "Empty response from Maxio." }, string.Empty)
            : unwrap(envelope);
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var errors = ParseErrors(body);
        _logger.LogWarning(
            "Maxio request {Method} {Path} returned {StatusCode}: {Errors}",
            response.RequestMessage?.Method ?? HttpMethod.Get,
            path,
            (int)response.StatusCode,
            string.Join("; ", errors));

        throw new MaxioApiException(response.StatusCode, path, errors, body);
    }

    private static IReadOnlyList<string> ParseErrors(string body)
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
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString() ?? string.Empty)
                        .Where(e => e.Length > 0)
                        .ToList();
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    return errors.EnumerateObject()
                        .Select(p => $"{p.Name}: {p.Value.GetString()}")
                        .ToList();
                }
            }

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var single)
                && single.ValueKind == JsonValueKind.String)
            {
                var message = single.GetString();
                return message is null ? Array.Empty<string>() : new[] { message };
            }
        }
        catch (JsonException)
        {
            // Fall through to a bounded raw-body representation.
        }

        return new[] { body.Length > 512 ? body[..512] : body };
    }
}
