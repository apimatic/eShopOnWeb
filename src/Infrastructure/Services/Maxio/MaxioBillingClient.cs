using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Thin transport layer over the Maxio Billing API (JSON, HTTP Basic authentication,
/// ".json" suffixed endpoints). Base address and credentials are configured on the named
/// <see cref="HttpClient"/> by the container; this class only issues requests, applies
/// pagination, parses error payloads and maps responses.
/// </summary>
public class MaxioBillingClient
{
    public const string HttpClientName = "Maxio";

    private const int MaxPageSize = 200;
    private const int MaxPages = 100;

    private readonly HttpClient _httpClient;
    private readonly IAppLogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IAppLogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <summary>
    /// GETs a resource, returning null when the API responds 404 (not found).
    /// </summary>
    public async Task<T?> TryGetAsync<T>(string path, Func<JsonElement, T> map, CancellationToken cancellationToken = default)
    {
        var (statusCode, body) = await SendAsync(HttpMethod.Get, path, content: null, cancellationToken);
        if (statusCode == (int)HttpStatusCode.NotFound)
        {
            return default;
        }

        EnsureSuccess(statusCode, body, path);
        using var document = JsonDocument.Parse(body);
        return map(document.RootElement);
    }

    /// <summary>
    /// GETs a resource, throwing <see cref="MaxioApiException"/> on any non-success response.
    /// </summary>
    public async Task<T> GetAsync<T>(string path, Func<JsonElement, T> map, CancellationToken cancellationToken = default)
    {
        var (statusCode, body) = await SendAsync(HttpMethod.Get, path, content: null, cancellationToken);
        EnsureSuccess(statusCode, body, path);
        using var document = JsonDocument.Parse(body);
        return map(document.RootElement);
    }

    /// <summary>
    /// POSTs a JSON payload (wrapped by the caller in the Maxio resource root key) and maps
    /// the response. Throws <see cref="MaxioApiException"/> on any non-success response,
    /// including HTTP 409 duplicate-submission rejections.
    /// </summary>
    public async Task<T> PostAsync<T>(string path, object payload, Func<JsonElement, T> map, CancellationToken cancellationToken = default)
    {
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var (statusCode, body) = await SendAsync(HttpMethod.Post, path, content, cancellationToken);
        EnsureSuccess(statusCode, body, path);
        using var document = JsonDocument.Parse(body);
        return map(document.RootElement);
    }

    /// <summary>
    /// GETs a paginated list endpoint and maps every element across all pages.
    /// Elements are mapped while each page document is alive, so mappings may capture
    /// values freely.
    /// </summary>
    public async Task<IReadOnlyList<T>> GetAllAsync<T>(string path, Func<JsonElement, T> map, CancellationToken cancellationToken = default)
    {
        var results = new List<T>();
        var page = 1;

        while (page <= MaxPages)
        {
            var separator = path.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            var (statusCode, body) = await SendAsync(
                HttpMethod.Get,
                $"{path}{separator}page={page}&per_page={MaxPageSize}",
                content: null,
                cancellationToken);

            EnsureSuccess(statusCode, body, path);

            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new MaxioApiException(statusCode, new[] { "Expected a JSON array response from a list endpoint." }, body);
            }

            var count = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                results.Add(map(element));
                count++;
            }

            if (count < MaxPageSize)
            {
                break;
            }

            page++;
        }

        return results;
    }

    private async Task<(int StatusCode, string Body)> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (content != null)
        {
            request.Content = content;
        }

        var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger.LogInformation("Maxio Billing API {Method} {Path} responded with status {StatusCode}.",
            method.Method, path, (int)response.StatusCode);
        return ((int)response.StatusCode, body);
    }

    private void EnsureSuccess(int statusCode, string body, string path)
    {
        if (statusCode >= 200 && statusCode < 300)
        {
            return;
        }

        throw new MaxioApiException(statusCode, ParseErrors(body), body);
    }

    private static IReadOnlyList<string> ParseErrors(string body)
    {
        var errors = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                switch (errorsElement.ValueKind)
                {
                    case JsonValueKind.Array:
                        foreach (var error in errorsElement.EnumerateArray())
                        {
                            errors.Add(error.ValueKind == JsonValueKind.String ? error.GetString()! : error.GetRawText());
                        }

                        break;
                    case JsonValueKind.Object:
                        foreach (var property in errorsElement.EnumerateObject())
                        {
                            foreach (var error in property.Value.EnumerateArray())
                            {
                                errors.Add($"{property.Name}: {error}");
                            }
                        }

                        break;
                    default:
                        errors.Add(errorsElement.ToString());
                        break;
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body (e.g. gateway HTML): the raw body is included in the message.
        }

        return errors;
    }
}