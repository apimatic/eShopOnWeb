using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Sends JSON requests to Maxio and translates failures into billing exceptions. Reads are retried; creates never are,
/// because their outcome has to be established first.
/// </summary>
internal class MaxioClient
{
    private const string UNAVAILABLE_MESSAGE = "Subscription billing is temporarily unavailable. Please try again later.";

    private static readonly TimeSpan[] _readRetryDelays = { TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1) };

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <returns>The resource, or null if it does not exist.</returns>
    public async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            var isLastAttempt = attempt == _readRetryDelays.Length;
            try
            {
                using var response = await _httpClient.GetAsync(path, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return await ReadAsync<T>(response, cancellationToken);
                }
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                await LogFailureAsync(response, cancellationToken);
                // Maxio asks to back off for minutes after a 429, so retrying one right away would only make things worse.
                if (isLastAttempt || (int)response.StatusCode < 500)
                {
                    throw new BillingUnavailableException(UNAVAILABLE_MESSAGE);
                }
            }
            catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
            {
                _logger.LogWarning(ex, "Maxio GET {Resource} failed", DescribeResource(path));
                // The caller has waited long enough after a timeout.
                if (isLastAttempt || ex is OperationCanceledException)
                {
                    throw new BillingUnavailableException(UNAVAILABLE_MESSAGE, ex);
                }
            }

            await Task.Delay(_readRetryDelays[attempt], cancellationToken);
        }
    }

    public async Task<TResponse> CreateAsync<TRequest, TResponse>(string path, TRequest request, CancellationToken cancellationToken)
        where TResponse : class
    {
        try
        {
            using var response = await _httpClient.PostAsJsonAsync(path, request, _jsonOptions, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await ReadAsync<TResponse>(response, cancellationToken);
            }

            var errors = await LogFailureAsync(response, cancellationToken);
            throw response.StatusCode switch
            {
                // The uniqueness token was seen before.
                HttpStatusCode.Conflict => new BillingWriteUnconfirmedException(),
                // "Reference: must be unique - that value has been taken.", also given while the first request is in flight.
                HttpStatusCode.UnprocessableEntity when errors.Any(e => e.StartsWith("Reference:", StringComparison.OrdinalIgnoreCase))
                    => new BillingWriteUnconfirmedException(),
                HttpStatusCode.UnprocessableEntity => new BillingRequestRejectedException(errors),
                >= HttpStatusCode.InternalServerError or HttpStatusCode.RequestTimeout => new BillingWriteUnconfirmedException(),
                _ => new BillingUnavailableException(UNAVAILABLE_MESSAGE)
            };
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Maxio POST {Resource} failed", DescribeResource(path));
            throw new BillingWriteUnconfirmedException(ex);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken)
            ?? throw new JsonException("Maxio returned an empty document.");
    }

    // HttpClient reports its own timeout as a cancellation too; only the caller's cancellation should pass through.
    private static bool IsTransportFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or System.IO.IOException or JsonException ||
        (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private async Task<IReadOnlyList<string>> LogFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        var level = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? LogLevel.Error : LogLevel.Warning;
        _logger.Log(level, "Maxio {Method} {Resource} returned {StatusCode}: {Errors}", response.RequestMessage?.Method,
            DescribeResource(response.RequestMessage?.RequestUri?.AbsolutePath), (int)response.StatusCode, string.Join(" ", errors));
        return errors;
    }

    // References in query strings contain user names, which do not belong in logs.
    private static string DescribeResource(string? path) => (path ?? string.Empty).Split('?')[0];

    // Errors are a list of messages, or an object of messages by field. Other bodies, like a proxy's HTML, are of no use.
    private static IReadOnlyList<string> ParseErrors(string body)
    {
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
                JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToList(),
                _ => new[] { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }
}
