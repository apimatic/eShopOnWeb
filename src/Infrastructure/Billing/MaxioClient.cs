using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public interface IMaxioClient
{
    /// <summary>GET a single resource. Returns null when Maxio answers 404.</summary>
    Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class;

    /// <summary>GET all pages of a list endpoint.</summary>
    Task<IReadOnlyList<T>> GetListAsync<T>(string path, CancellationToken cancellationToken);

    /// <summary>POST a root-keyed resource with the required uniqueness_token.</summary>
    Task<T> PostAsync<T>(string path, string rootKey, object resource, Guid uniquenessToken, CancellationToken cancellationToken) where T : class;
}

/// <summary>
/// Thin HTTP client for Maxio Advanced Billing (Billing API).
/// Documentation: https://developers.maxio.com (maxio-docs MCP server).
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private const int MaxPages = 20;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioRequestGate _requestGate;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> settings, MaxioRequestGate requestGate)
    {
        _httpClient = httpClient;
        _requestGate = requestGate;

        var value = settings.Value;
        value.Validate();

        _httpClient.BaseAddress = new Uri(value.ResolveBaseAddress());
        // Billing API uses HTTP Basic with the API key as username and "X" as password.
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{value.ApiKey}:X")));
        _httpClient.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "eShopOnWeb-Maxio/1.0");
    }

    public async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await ReadBodyAsync(response, cancellationToken);
        return string.IsNullOrWhiteSpace(body) ? null : JsonSerializer.Deserialize<T>(body, JsonOptions);
    }

    public async Task<IReadOnlyList<T>> GetListAsync<T>(string path, CancellationToken cancellationToken)
    {
        var results = new List<T>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var pagePath = path.Contains('?')
                ? $"{path}&page={page}"
                : $"{path}?page={page}";

            using var request = new HttpRequestMessage(HttpMethod.Get, pagePath);
            using var response = await SendAsync(request, cancellationToken);
            var body = await ReadBodyAsync(response, cancellationToken);

            if (string.IsNullOrWhiteSpace(body))
            {
                break;
            }

            var pageItems = JsonSerializer.Deserialize<List<T>>(body, JsonOptions) ?? new List<T>();
            results.AddRange(pageItems);

            if (pageItems.Count == 0)
            {
                break;
            }
        }

        return results;
    }

    public async Task<T> PostAsync<T>(string path, string rootKey, object resource, Guid uniquenessToken, CancellationToken cancellationToken) where T : class
    {
        var resourceNode = JsonSerializer.SerializeToNode(resource, JsonOptions) as JsonObject
            ?? throw new InvalidOperationException("Maxio request payload must serialize to a JSON object.");

        var payload = new JsonObject
        {
            [rootKey] = resourceNode,
            // Maxio rejects the same uniqueness_token within 60 minutes, making retries safe.
            ["uniqueness_token"] = uniquenessToken.ToString()
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(payload.ToJsonString(JsonOptions), Encoding.UTF8, "application/json")
        };
        using var response = await SendAsync(request, cancellationToken);
        var body = await ReadBodyAsync(response, cancellationToken);

        return JsonSerializer.Deserialize<T>(body, JsonOptions)
            ?? throw new InvalidOperationException($"Maxio returned an empty response for POST {path}.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _requestGate.WaitAsync(cancellationToken);
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw MaxioApiException.From(response.StatusCode, body);
        }

        return body;
    }
}
