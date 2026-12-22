using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Thin HTTP client for the Maxio Advanced Billing REST API.
/// Authentication is HTTP Basic with the API key as the username and the literal "x"
/// as the password (the scheme documented by Maxio and used by the official SDKs).
/// Configuration is validated lazily on first use so that a missing configuration
/// surfaces as a catchable <see cref="MaxioConfigurationException"/> rather than a
/// DI activation failure.
/// </summary>
public sealed class MaxioApiClient : IDisposable
{
    private const string BasicAuthPassword = "x";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly IOptions<MaxioOptions> _options;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _configured;
    private bool _disposed;

    public MaxioApiClient(IOptions<MaxioOptions> options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _httpClient = new HttpClient { Timeout = RequestTimeout };
    }

    public async Task<TResponse> GetAsync<TResponse>(string path, CancellationToken cancellationToken = default)
    {
        await EnsureConfiguredAsync(cancellationToken).ConfigureAwait(false);
        using var response = await SendAsync(() => _httpClient.GetAsync(path, cancellationToken)).ConfigureAwait(false);
        return await ReadAsync<TResponse>(response, path).ConfigureAwait(false);
    }

    /// <summary>Like <see cref="GetAsync{T}"/> but returns null when the API responds 404.</summary>
    public async Task<TResponse?> GetOrNullAsync<TResponse>(string path, CancellationToken cancellationToken = default)
    {
        await EnsureConfiguredAsync(cancellationToken).ConfigureAwait(false);
        using var response = await SendAsync(() => _httpClient.GetAsync(path, cancellationToken)).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return default;
        }

        return await ReadAsync<TResponse>(response, path).ConfigureAwait(false);
    }

    public async Task<TResponse> PostAsync<TResponse>(string path, object body, CancellationToken cancellationToken = default)
    {
        await EnsureConfiguredAsync(cancellationToken).ConfigureAwait(false);
        var json = System.Text.Json.JsonSerializer.Serialize(body);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await SendAsync(() => _httpClient.PostAsync(path, content, cancellationToken)).ConfigureAwait(false);
        return await ReadAsync<TResponse>(response, path).ConfigureAwait(false);
    }

    private async Task EnsureConfiguredAsync(CancellationToken cancellationToken)
    {
        if (_configured)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_configured)
            {
                return;
            }

            var settings = _options.Value ?? throw new MaxioConfigurationException($"{MaxioOptions.SectionName} configuration is missing.");

            if (string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                throw new MaxioConfigurationException(
                    $"{MaxioOptions.SectionName}:ApiKey is not configured. Set it via user-secrets or the Maxio__ApiKey environment variable.");
            }

            _httpClient.BaseAddress = settings.ResolveBaseUrl();
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:{BasicAuthPassword}"));
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            _httpClient.DefaultRequestHeaders.Accept.Clear();
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            _configured = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            return await send().ConfigureAwait(false);
        }
        catch (TaskCanceledException)
        {
            throw new MaxioApiException(0, Array.Empty<string>(), "The request to the Maxio API timed out.");
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException(0, Array.Empty<string>(), $"Could not reach the Maxio API: {ex.Message}");
        }
    }

    private static async Task<TResponse> ReadAsync<TResponse>(HttpResponseMessage response, string path)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioApiException(
                (int)response.StatusCode,
                MaxioResponseParser.ExtractErrors(body),
                body);
        }

        var result = System.Text.Json.JsonSerializer.Deserialize<TResponse>(body, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        if (result is null)
        {
            throw new MaxioApiException((int)response.StatusCode, Array.Empty<string>(), $"Empty response from {path}.");
        }

        return result;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _httpClient.Dispose();
            _initLock.Dispose();
            _disposed = true;
        }
    }
}