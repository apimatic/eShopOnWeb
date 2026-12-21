using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

/// <summary>
/// Maxio Advanced Billing uses HTTP Basic authentication with the API key as the
/// user name (any non-empty password) and JSON responses wrapped in a resource
/// name, e.g. <c>{"subscription": {...}}</c> or <c>[{"product": {...}}]</c>.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private const int MaxGetAttempts = 3;

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
        _httpClient.BaseAddress = new Uri(_settings.GetBaseUrl(), UriKind.Absolute);
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:X")));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-Subscriptions/1.0");
    }

    public Task<JsonElement> GetAsync(string relativePath, CancellationToken cancellationToken = default)
        => SendWithRetriesAsync(() => new HttpRequestMessage(HttpMethod.Get, relativePath), relativePath, cancellationToken);

    public Task<JsonElement> PostAsync(string relativePath, object payload, CancellationToken cancellationToken = default)
        => SendOnceAsync(
            () => new HttpRequestMessage(HttpMethod.Post, relativePath)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            },
            relativePath,
            cancellationToken);

    private async Task<JsonElement> SendWithRetriesAsync(Func<HttpRequestMessage> requestFactory, string relativePath,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendOnceAsync(requestFactory, relativePath, cancellationToken);
            }
            catch (MaxioApiException exception) when (attempt < MaxGetAttempts && IsTransient(exception.StatusCode))
            {
                var delay = TimeSpan.FromMilliseconds(200 * (1 << (attempt - 1)));
                _logger.LogWarning("Maxio GET {Path} failed with status {Status}; retrying in {Delay}ms.",
                    relativePath, exception.StatusCode, delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private static bool IsTransient(int statusCode) =>
        statusCode == 429 || statusCode == 408 || statusCode >= 500;

    private async Task<JsonElement> SendOnceAsync(Func<HttpRequestMessage> requestFactory, string relativePath,
        CancellationToken cancellationToken)
    {
        using var request = requestFactory();
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw BuildException(response.StatusCode, body, relativePath);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new MaxioApiException((int)response.StatusCode,
                $"Maxio returned an empty response for {relativePath}.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new MaxioApiException((int)response.StatusCode,
                $"Maxio returned malformed JSON for {relativePath}.", new[] { exception.Message });
        }
    }

    private static MaxioApiException BuildException(HttpStatusCode statusCode, string body, string relativePath)
    {
        var errors = ExtractErrors(body);
        var message = $"Maxio request to {relativePath} failed with status {(int)statusCode}.";
        return new MaxioApiException((int)statusCode, message, errors);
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
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Array.Empty<string>();
            }

            var errors = new List<string>();
            if (root.TryGetProperty("errors", out var providerErrors))
            {
                CollectErrors(providerErrors, errors);
            }
            if (errors.Count == 0 && root.TryGetProperty("error", out var singleError)
                && singleError.ValueKind == JsonValueKind.String)
            {
                errors.Add(singleError.GetString()!);
            }
            if (errors.Count == 0 && root.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String)
            {
                errors.Add(message.GetString()!);
            }
            return errors;
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static void CollectErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var text = element.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    errors.Add(text);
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
                    if (property.Value.ValueKind == JsonValueKind.String
                        && string.Equals(property.Name, "message", StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add(property.Value.GetString()!);
                    }
                    else
                    {
                        CollectErrors(property.Value, errors);
                    }
                }
                break;
        }
    }
}
