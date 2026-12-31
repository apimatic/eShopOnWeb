using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// HTTP transport for the Maxio Advanced Billing API: base address, authentication, retries and error mapping.
/// </summary>
public class MaxioApiClient
{
    private const int MaxReadAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>Reads a resource. Returns null when Maxio answers 404.</summary>
    public async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        EnsureConfigured();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
                return await ReadAsync<T>(response, cancellationToken);
            }
            catch (TransientMaxioException ex) when (attempt < MaxReadAttempts)
            {
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(250 * attempt * attempt);
                _logger.LogWarning("Maxio read attempt {Attempt} failed: {Reason}. Retrying.", attempt, ex.Message);
                await Task.Delay(delay < MaxRetryDelay ? delay : MaxRetryDelay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Creates a resource. Never retried here: after a timeout it is unknown whether Maxio applied the request.
    /// </summary>
    public async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        EnsureConfigured();

        using var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private void EnsureConfigured()
    {
        var missing = _settings.MissingKeys();
        if (missing.Count > 0)
        {
            _logger.LogError("Subscription billing is not configured. Missing: {Keys}", string.Join(", ", missing));
            throw new BillingException(BillingFailure.NotConfigured, "Subscription billing is not configured.");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(_settings.ResolveBaseAddress(), path));
        // Basic auth as defined by the specification: the API key is the user name, the password is "x".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new TransientMaxioException("The billing service could not be reached.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TransientMaxioException("The billing service did not answer in time.", ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await ToExceptionAsync(response, cancellationToken);
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken)
                ?? throw new BillingException(BillingFailure.Unavailable, "The billing service returned an empty response.");
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio returned a response that does not match the expected schema");
            throw new BillingException(BillingFailure.Unavailable,
                "The billing service returned an unreadable response.", innerException: ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = response.StatusCode;
        var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        _logger.LogWarning("Maxio {Method} {Path} failed with status {StatusCode}: {Errors}",
            response.RequestMessage?.Method, response.RequestMessage?.RequestUri?.AbsolutePath,
            (int)status, string.Join("; ", errors));

        if (status == HttpStatusCode.TooManyRequests || (int)status >= 500)
        {
            return new TransientMaxioException("The billing service is temporarily unavailable.",
                retryAfter: response.Headers.RetryAfter?.Delta);
        }

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            return new BillingException(BillingFailure.Misconfigured, "The billing service is not set up correctly.");
        }

        return new BillingException(BillingFailure.Rejected, "The billing service rejected the request.", errors);
    }

    /// <summary>
    /// The specification describes "errors" as an array of messages (Error-List-Response) or as an object
    /// keyed by field (Customer-Error-Response).
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                _ => new[] { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private sealed class TransientMaxioException : BillingException
    {
        public TransientMaxioException(string message, Exception? innerException = null, TimeSpan? retryAfter = null)
            : base(BillingFailure.Unavailable, message, innerException: innerException)
        {
            RetryAfter = retryAfter;
        }

        public TimeSpan? RetryAfter { get; }
    }
}
