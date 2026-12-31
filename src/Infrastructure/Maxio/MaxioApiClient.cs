using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP transport for the Maxio Advanced Billing API: base address, basic authentication,
/// retries for reads and translation of failures into <see cref="BillingException"/>s.
/// </summary>
public class MaxioApiClient
{
    private const int MaxReadAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    /// <returns>Null when the API answers 404.</returns>
    public Task<T?> GetOrDefaultAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, body: null, notFoundAsNull: true, cancellationToken);

    public async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        (await SendAsync<T>(HttpMethod.Get, path, body: null, notFoundAsNull: false, cancellationToken))!;

    public async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class =>
        (await SendAsync<T>(HttpMethod.Post, path, body, notFoundAsNull: false, cancellationToken))!;

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool notFoundAsNull,
        CancellationToken cancellationToken) where T : class
    {
        // Writes are never retried: a lost response does not mean the write did not happen.
        var attempts = method == HttpMethod.Get ? MaxReadAttempts : 1;
        // Query strings carry shopper identifiers, so only the path is logged.
        var logPath = path.Split('?')[0];

        for (var attempt = 1; ; attempt++)
        {
            using var request = CreateRequest(method, path, body);
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException
                || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogWarning(ex, "Maxio {Method} /{Path} failed (attempt {Attempt}).", method, logPath, attempt);
                if (attempt < attempts)
                {
                    await Task.Delay(Backoff(attempt), cancellationToken);
                    continue;
                }

                throw new BillingUnavailableException("The billing system could not be reached.", ex);
            }

            using (response)
            {
                var status = response.StatusCode;
                _logger.LogInformation("Maxio {Method} /{Path} responded {StatusCode}.", method, logPath, (int)status);

                if (response.IsSuccessStatusCode)
                {
                    return await ReadBodyAsync<T>(response, cancellationToken);
                }

                if (status == HttpStatusCode.NotFound && notFoundAsNull)
                {
                    return null;
                }

                var transient = status == HttpStatusCode.TooManyRequests || (int)status >= 500;
                if (transient && attempt < attempts)
                {
                    await Task.Delay(RetryDelay(response, attempt), cancellationToken);
                    continue;
                }

                var errors = await ReadErrorsAsync(response, cancellationToken);
                _logger.LogWarning("Maxio {Method} /{Path} failed with {StatusCode}: {Errors}",
                    method, logPath, (int)status, string.Join(" ", errors));

                throw status switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                        new BillingConfigurationException("The billing system refused the API credentials."),
                    HttpStatusCode.UnprocessableEntity => new BillingRejectedException(errors),
                    _ => new BillingUnavailableException($"The billing system responded with status {(int)status}.")
                };
            }
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, object? body)
    {
        // Appended as text so that a path in a configured base URL is preserved.
        var request = new HttpRequestMessage(method, $"{_options.GetBaseUrl().TrimEnd('/')}/{path}");
        // Spec security scheme: basic auth with the API key as user name and "x" as password.
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.RequireApiKey()}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        }

        return request;
    }

    private static async Task<T> ReadBodyAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new BillingUnavailableException("The billing system returned an empty response.");
        }
        catch (JsonException ex)
        {
            throw new BillingUnavailableException("The billing system returned an unreadable response.", ex);
        }
    }

    /// <summary>
    /// The spec's error models put messages under "errors" (an array, or an object of field to
    /// message) or under "error" (a string).
    /// </summary>
    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Array.Empty<string>();
            }

            if (root.TryGetProperty("errors", out var errors))
            {
                return errors.ValueKind switch
                {
                    JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                    JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                    _ => new[] { errors.ToString() }
                };
            }

            return root.TryGetProperty("error", out var error) ? new[] { error.ToString() } : Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt - 1));

    private static TimeSpan RetryDelay(HttpResponseMessage response, int attempt)
    {
        var requested = response.Headers.RetryAfter?.Delta;
        if (requested is null)
        {
            return Backoff(attempt);
        }

        return requested.Value < MaxRetryDelay ? requested.Value : MaxRetryDelay;
    }
}
