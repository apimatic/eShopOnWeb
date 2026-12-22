using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Response from the Maxio Billing API: the HTTP status code plus the parsed JSON body
/// (when the response carried a JSON body).
/// </summary>
public sealed class MaxioHttpResponse
{
    public MaxioHttpResponse(System.Net.HttpStatusCode statusCode, JsonElement? root)
    {
        StatusCode = statusCode;
        Root = root;
    }

    public System.Net.HttpStatusCode StatusCode { get; }

    public JsonElement? Root { get; }

    public bool IsSuccess => (int)StatusCode is >= 200 and <= 299;

    public List<string> ErrorMessages() => MaxioJson.GetErrorMessages(Root);
}

/// <summary>
/// Thin HTTP wrapper around the Maxio Billing API.
/// Handles base-address resolution, HTTP Basic authentication (API key as username, "X" as
/// password), JSON content negotiation and transport-level error translation. Business-level
/// interpretation of status codes (404 lookups, 409 duplicate submissions, 422 validation)
/// lives in <see cref="MaxioSubscriptionService"/>.
/// </summary>
public class MaxioBillingClient
{
    public const string HttpClientName = "maxio-billing";

    private const string JsonContentType = "application/json";

    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;
    private readonly HttpClient _httpClient;

    public MaxioBillingClient(IHttpClientFactory httpClientFactory, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _options = options.Value;
        _logger = logger;
        _httpClient = httpClientFactory.CreateClient(HttpClientName);
        _httpClient.BaseAddress = new Uri(_options.ResolveBaseUrl());
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Accept.Clear();
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonContentType));

        _options.EnsureApiKeyConfigured();
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public Task<MaxioHttpResponse> GetAsync(string pathWithQuery, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, pathWithQuery, body: null, cancellationToken);

    public Task<MaxioHttpResponse> PostAsync(string path, object body, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, path, body, cancellationToken);

    private async Task<MaxioHttpResponse> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, JsonContentType);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Network error calling the Maxio Billing API ({Method} {Path}).", method, path);
            throw new MaxioApiException("Could not reach the Maxio Billing API. Check 'Maxio:BaseUrl'/'Maxio:Subdomain' and network connectivity.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Timeout calling the Maxio Billing API ({Method} {Path}).", method, path);
            throw new MaxioApiException("The Maxio Billing API request timed out.", ex);
        }

        using (response)
        {
            JsonElement? root = null;
            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (contentType is null || contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        root = JsonDocument.Parse(json).RootElement.Clone();
                    }
                    catch (JsonException ex)
                    {
                        _logger.LogWarning(ex, "Maxio Billing API returned a non-JSON body with status {StatusCode}.", (int)response.StatusCode);
                    }
                }
            }

            return new MaxioHttpResponse(response.StatusCode, root);
        }
    }
}