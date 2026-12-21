using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Integrations.Maxio;

/// <summary>
/// Typed client for Maxio Advanced Billing. Authentication is HTTP Basic with the API key
/// as the user name and "x" as the password (official Maxio authentication guide).
/// </summary>
public sealed class MaxioApiClient : IMaxioApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <summary>Configures the typed client's address, authentication and headers.</summary>
    public static void Configure(HttpClient client, MaxioOptions options)
    {
        var baseUrl = options.ResolveBaseUrl();
        client.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);
        client.Timeout = TimeSpan.FromSeconds(30);

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x"));
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
        client.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<T?> TryGetAsync<T>(string path, CancellationToken cancellationToken = default) where T : class
    {
        using var response = await SendAsync(HttpMethod.Get, path, content: null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadSuccessfulAsync<T>(path, response, cancellationToken);
    }

    public async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken = default) where T : class
    {
        using var response = await SendAsync(HttpMethod.Get, path, content: null, cancellationToken);
        return await ReadSuccessfulAsync<T>(path, response, cancellationToken);
    }

    public async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken = default) where T : class
    {
        var json = JsonSerializer.Serialize(body);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await SendAsync(HttpMethod.Post, path, content, cancellationToken);
        return await ReadSuccessfulAsync<T>(path, response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (content is not null)
        {
            request.Content = content;
        }

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Could not reach Maxio for {Path}", path);
            throw new MaxioApiException(502, "The Maxio billing service could not be reached.");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio request timed out for {Path}", path);
            throw new MaxioApiException(504, "The Maxio billing service did not respond in time.");
        }
    }

    private async Task<T> ReadSuccessfulAsync<T>(string path, HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            var message = await ReadErrorAsync(response, cancellationToken);
            _logger.LogWarning("Maxio request {Path} failed with status {Status}: {Message}", path, status, message);
            throw new MaxioApiException(status, message);
        }

        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new MaxioApiException(502, $"Maxio returned an empty response for {path}.");
        }

        try
        {
            return JsonSerializer.Deserialize<T>(payload, JsonOptions)
                ?? throw new MaxioApiException(502, $"Maxio returned an unexpected response for {path}.");
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Could not parse Maxio response for {Path}", path);
            throw new MaxioApiException(502, $"Maxio returned an unexpected response for {path}.");
        }
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return $"Maxio returned HTTP {status}.";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var messages = new List<string>();

            if (document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in errors.EnumerateArray())
                    {
                        AddError(messages, item);
                    }
                }
                else if (errors.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in errors.EnumerateObject())
                    {
                        AddError(messages, property.Value);
                    }
                }
            }

            if (messages.Count == 0 && document.RootElement.TryGetProperty("error", out var single) && single.ValueKind == JsonValueKind.String)
            {
                messages.Add(single.GetString() ?? string.Empty);
            }

            var text = string.Join("; ", messages.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct());
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text.Length > 500 ? text[..500] : text;
            }
        }
        catch (JsonException)
        {
            // Not JSON (or an unexpected shape) - fall back to a status-only message.
            // The raw response is deliberately never returned to the caller.
        }

        return $"Maxio returned HTTP {status}.";
    }

    private static void AddError(ICollection<string> messages, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                messages.Add(element.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AddError(messages, item);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    AddError(messages, property.Value);
                }
                break;
        }
    }
}
