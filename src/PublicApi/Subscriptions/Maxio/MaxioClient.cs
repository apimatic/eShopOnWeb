using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>
/// HTTP client for the Maxio Advanced Billing API.
/// Authentication is HTTP Basic with the API key as the user name and "X" as
/// the password, per the Maxio API authentication reference.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private const int MaxAttempts = 3;
    private const int PageSize = 200;
    private const int MaxPages = 10;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _settings = options.Value;
        _logger = logger;

        _httpClient.BaseAddress = new Uri(_settings.ApiBaseUrl);
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("eShopOnWeb-Maxio", "1.0"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString($"handle:{_settings.ProductFamilyHandle}");
        var plans = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/{family}/products.json?page={page}&per_page={PageSize}";
            var batch = await SendAsync<List<MaxioProductEnvelope>>(HttpMethod.Get, path, null,
                cancellationToken, allowNotFound: true) ?? new List<MaxioProductEnvelope>();

            plans.AddRange(batch
                .Where(item => item.Product is not null && string.IsNullOrEmpty(item.Product.ArchivedAt))
                .Select(item => item.Product));

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Get, path, null,
            cancellationToken, allowNotFound: true);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, string firstName,
        string lastName, string uniquenessToken, CancellationToken cancellationToken)
    {
        var request = new CreateMaxioCustomerRequest
        {
            Customer = new CustomerPayload
            {
                Reference = reference,
                Email = email,
                FirstName = firstName,
                LastName = lastName
            },
            UniquenessToken = uniquenessToken
        };

        var response = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", request,
            cancellationToken);

        return response?.Customer ?? throw new MaxioApiException(HttpStatusCode.BadGateway,
            new[] { "Maxio returned an empty customer response." });
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json?page=1&per_page={PageSize}";
        var subscriptions = await SendAsync<List<MaxioSubscriptionEnvelope>>(HttpMethod.Get, path, null,
            cancellationToken, allowNotFound: true) ?? new List<MaxioSubscriptionEnvelope>();

        return subscriptions.Where(item => item.Subscription is not null)
            .Select(item => item.Subscription).ToList();
    }

    public async Task<MaxioSubscription?> GetSubscriptionAsync(long subscriptionId, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Get,
            $"subscriptions/{subscriptionId}.json", null, cancellationToken, allowNotFound: true);
        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle,
        string reference, string uniquenessToken, CancellationToken cancellationToken)
    {
        var request = new CreateMaxioSubscriptionRequest
        {
            Subscription = new SubscriptionPayload
            {
                CustomerId = customerId,
                ProductHandle = productHandle,
                Reference = reference,
                PaymentCollectionMethod = "remittance"
            },
            UniquenessToken = uniquenessToken
        };

        var response = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", request,
            cancellationToken);

        return response?.Subscription ?? throw new MaxioApiException(HttpStatusCode.BadGateway,
            new[] { "Maxio returned an empty subscription response." });
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken, bool allowNotFound = false) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = BuildRequest(method, path, body);
            HttpResponseMessage response;

            try
            {
                response = await _httpClient.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException ex) when (attempt < MaxAttempts)
            {
                _logger.LogWarning(ex, "Maxio request to {Path} failed on attempt {Attempt}; retrying.", path, attempt);
                await DelayAsync(attempt, cancellationToken);
                continue;
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        return null;
                    }

                    try
                    {
                        return JsonSerializer.Deserialize<T>(content, JsonOptions);
                    }
                    catch (JsonException ex)
                    {
                        throw new MaxioApiException(response.StatusCode,
                            new[] { "Maxio returned a response that could not be parsed." }, ex.Message);
                    }
                }

                if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
                {
                    return null;
                }

                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                var errors = ExtractErrors(errorBody, response.StatusCode);

                if (attempt < MaxAttempts && ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500))
                {
                    _logger.LogWarning("Maxio request to {Path} returned {Status} on attempt {Attempt}; retrying.",
                        path, (int)response.StatusCode, attempt);
                    await DelayAsync(attempt, cancellationToken);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.Conflict &&
                    errors.Any(error => error.Contains("DuplicatePrevention", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new MaxioDuplicateSubmissionException();
                }

                throw new MaxioApiException(response.StatusCode, errors);
            }
        }
    }

    private static HttpRequestMessage BuildRequest(HttpMethod method, string path, object? body)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8,
                "application/json");
        }

        return request;
    }

    private static async Task DelayAsync(int attempt, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), cancellationToken);
    }

    private static IReadOnlyList<string> ExtractErrors(string body, HttpStatusCode statusCode)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("errors", out var errors))
                {
                    if (errors.ValueKind == JsonValueKind.Array)
                    {
                        return errors.EnumerateArray().Select(item => item.ToString())
                            .Where(message => !string.IsNullOrWhiteSpace(message)).ToList();
                    }

                    if (errors.ValueKind == JsonValueKind.Object)
                    {
                        return errors.EnumerateObject()
                            .SelectMany(property => property.Value.ValueKind == JsonValueKind.Array
                                ? property.Value.EnumerateArray().Select(item => $"{property.Name}: {item}")
                                : new[] { $"{property.Name}: {property.Value}" })
                            .ToList();
                    }

                    if (errors.ValueKind == JsonValueKind.String)
                    {
                        return new[] { errors.GetString() ?? string.Empty };
                    }
                }
            }
            catch (JsonException)
            {
                // Fall through to the generic message; never echo raw bodies we cannot parse.
            }
        }

        return new[] { $"Maxio returned HTTP {(int)statusCode}." };
    }
}
