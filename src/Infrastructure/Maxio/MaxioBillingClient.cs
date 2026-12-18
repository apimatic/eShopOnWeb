using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioBillingClient : IMaxioBillingClient, IDisposable
{
    private const int MaxAttempts = 3;
    private const int PageSize = 200;

    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;
    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly SemaphoreSlim _siteLock = new(1, 1);
    private string? _paymentCollectionMethod;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public MaxioBillingClient(IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _options = options.Value;
        _logger = logger;
        _baseUri = new Uri(_options.ResolveBaseUrl(), UriKind.Absolute);

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = new List<SubscriptionPlan>();
        var family = Uri.EscapeDataString($"handle:{_options.ProductFamilyHandle}");

        for (var page = 1; page <= 100; page++)
        {
            var path = $"product_families/{family}/products.json?page={page}&per_page={PageSize}&include_archived=false";
            var items = await SendAsync<List<ProductEnvelope>>(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            if (items is null || items.Count == 0)
            {
                break;
            }

            foreach (var item in items)
            {
                if (item.Product is not null)
                {
                    plans.Add(MapPlan(item.Product));
                }
            }

            if (items.Count < PageSize)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<SubscriptionPlan?> GetPlanByHandleAsync(string handle, CancellationToken cancellationToken = default)
    {
        var path = $"products/handle/{Uri.EscapeDataString(handle)}.json";
        var envelope = await SendAsync<ProductEnvelope>(HttpMethod.Get, path, null, cancellationToken, allowNotFound: true).ConfigureAwait(false);
        var product = envelope?.Product;
        if (product is null)
        {
            return null;
        }

        var familyHandle = product.ProductFamily?.Handle;
        if (!string.Equals(familyHandle, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return MapPlan(product);
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Get, path, null, cancellationToken, allowNotFound: true).ConfigureAwait(false);
        return envelope?.Customer is null ? null : MapCustomer(envelope.Customer);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(SubscriberProfile profile, string uniquenessToken, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["first_name"] = profile.FirstName,
                ["last_name"] = profile.LastName,
                ["email"] = profile.Email,
                ["reference"] = profile.UserId
            },
            ["uniqueness_token"] = uniquenessToken
        };

        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", payload, cancellationToken).ConfigureAwait(false);
        if (envelope?.Customer is null)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio did not return a customer in the create customer response.");
        }

        return MapCustomer(envelope.Customer);
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var items = await SendAsync<List<SubscriptionEnvelope>>(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
        if (items is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        return items
            .Where(item => item.Subscription is not null)
            .Select(item => MapSubscription(item.Subscription!))
            .ToList();
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string uniquenessToken, CancellationToken cancellationToken = default)
    {
        var paymentCollectionMethod = await GetPaymentCollectionMethodAsync(cancellationToken).ConfigureAwait(false);
        var payload = new Dictionary<string, object?>
        {
            ["subscription"] = new Dictionary<string, object?>
            {
                ["product_handle"] = productHandle,
                ["customer_id"] = customerId,
                ["payment_collection_method"] = paymentCollectionMethod
            },
            ["uniqueness_token"] = uniquenessToken
        };

        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", payload, cancellationToken).ConfigureAwait(false);
        if (envelope?.Subscription is null)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio did not return a subscription in the create subscription response.");
        }

        return MapSubscription(envelope.Subscription);
    }

    private async Task<string> GetPaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_paymentCollectionMethod is not null)
        {
            return _paymentCollectionMethod;
        }

        await _siteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_paymentCollectionMethod is not null)
            {
                return _paymentCollectionMethod;
            }

            var envelope = await SendAsync<SiteEnvelope>(HttpMethod.Get, "site.json", null, cancellationToken).ConfigureAwait(false);
            var relationshipInvoicingEnabled = envelope?.Site?.RelationshipInvoicingEnabled ?? true;
            _paymentCollectionMethod = relationshipInvoicingEnabled ? "remittance" : "invoice";
            return _paymentCollectionMethod;
        }
        catch (MaxioApiException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Unable to read Maxio site configuration; defaulting to remittance payment collection.");
            _paymentCollectionMethod = "remittance";
            return _paymentCollectionMethod;
        }
        catch (JsonException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Unable to read Maxio site configuration; defaulting to remittance payment collection.");
            _paymentCollectionMethod = "remittance";
            return _paymentCollectionMethod;
        }
        finally
        {
            _siteLock.Release();
        }
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        var requestUri = new Uri(_baseUri, relativePath.TrimStart('/'));
        var body = payload is null ? null : JsonSerializer.Serialize(payload, _jsonOptions);

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(method, requestUri);
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                if (attempt < MaxAttempts)
                {
                    await DelayAsync(attempt, null, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new MaxioApiException(HttpStatusCode.BadGateway, $"Unable to reach Maxio: {ex.Message}");
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt < MaxAttempts)
                {
                    await DelayAsync(attempt, null, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new MaxioApiException(HttpStatusCode.GatewayTimeout, "The Maxio request timed out.");
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        return default;
                    }

                    return JsonSerializer.Deserialize<T>(content, _jsonOptions);
                }

                if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
                {
                    return default;
                }

                var retryable = (int)response.StatusCode == 429 || (int)response.StatusCode >= 500;
                if (retryable && attempt < MaxAttempts)
                {
                    await DelayAsync(attempt, response.Headers.RetryAfter?.Delta, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var errors = ParseErrors(errorContent);
                var message = errors.Count > 0
                    ? string.Join("; ", errors)
                    : $"Maxio API request failed with status {(int)response.StatusCode}.";

                _logger.LogWarning(
                    "Maxio API request {Method} {Path} failed with status {StatusCode}: {Message}",
                    method.Method,
                    relativePath,
                    (int)response.StatusCode,
                    message);

                throw new MaxioApiException(response.StatusCode, message, errors, errorContent);
            }
        }

        throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio API request failed after retries.");
    }

    private static async Task DelayAsync(int attempt, TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        var delay = retryAfter ?? TimeSpan.FromMilliseconds(200 * Math.Pow(2, attempt - 1));
        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }
        else if (delay > TimeSpan.FromSeconds(5))
        {
            delay = TimeSpan.FromSeconds(5);
        }

        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<string> ParseErrors(string? content)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(content))
        {
            return errors;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                if (errorsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in errorsElement.EnumerateArray())
                    {
                        errors.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : item.ToString());
                    }
                }
                else if (errorsElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in errorsElement.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in property.Value.EnumerateArray())
                            {
                                errors.Add($"{property.Name}: {item}");
                            }
                        }
                        else
                        {
                            errors.Add($"{property.Name}: {property.Value}");
                        }
                    }
                }
                else if (errorsElement.ValueKind == JsonValueKind.String)
                {
                    errors.Add(errorsElement.GetString() ?? string.Empty);
                }
            }
        }
        catch (JsonException)
        {
            errors.Add(content.Trim());
        }

        if (errors.Count == 0)
        {
            errors.Add(content.Trim());
        }

        return errors.Where(error => !string.IsNullOrWhiteSpace(error)).ToList();
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            RequiresPaymentMethod = product.RequireCreditCard ?? false,
            TrialPriceInCents = product.TrialPriceInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            ProductFamilyHandle = product.ProductFamily?.Handle ?? string.Empty,
            ProductFamilyName = product.ProductFamily?.Name ?? string.Empty,
            Archived = product.ArchivedAt.HasValue
        };
    }

    private static MaxioCustomer MapCustomer(MaxioCustomerDto customer)
    {
        return new MaxioCustomer
        {
            Id = customer.Id,
            Reference = customer.Reference,
            Email = customer.Email ?? string.Empty,
            FirstName = customer.FirstName ?? string.Empty,
            LastName = customer.LastName ?? string.Empty
        };
    }

    private static BillingSubscription MapSubscription(MaxioSubscriptionDto subscription)
    {
        return new BillingSubscription
        {
            Id = subscription.Id,
            State = subscription.State ?? string.Empty,
            CustomerId = subscription.Customer?.Id ?? 0,
            CustomerReference = subscription.Customer?.Reference,
            ProductId = subscription.Product?.Id ?? 0,
            ProductHandle = subscription.Product?.Handle ?? string.Empty,
            ProductName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            Interval = subscription.Product?.Interval ?? 0,
            IntervalUnit = subscription.Product?.IntervalUnit ?? string.Empty,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CreatedAt = subscription.CreatedAt,
            UpdatedAt = subscription.UpdatedAt
        };
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class SiteEnvelope
    {
        public MaxioSite? Site { get; set; }
    }

    private sealed class MaxioSite
    {
        public bool? RelationshipInvoicingEnabled { get; set; }
    }

    private sealed class ProductEnvelope
    {
        public MaxioProduct? Product { get; set; }
    }

    private sealed class MaxioProduct
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? Handle { get; set; }
        public string? Description { get; set; }
        public long PriceInCents { get; set; }
        public int Interval { get; set; }
        public string? IntervalUnit { get; set; }
        public long? TrialPriceInCents { get; set; }
        public int? TrialInterval { get; set; }
        public string? TrialIntervalUnit { get; set; }
        public bool? RequireCreditCard { get; set; }
        public DateTimeOffset? ArchivedAt { get; set; }
        public MaxioProductFamily? ProductFamily { get; set; }
    }

    private sealed class MaxioProductFamily
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? Handle { get; set; }
    }

    private sealed class CustomerEnvelope
    {
        public MaxioCustomerDto? Customer { get; set; }
    }

    private sealed class MaxioCustomerDto
    {
        public int Id { get; set; }
        public string? Reference { get; set; }
        public string? Email { get; set; }
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
    }

    private sealed class SubscriptionEnvelope
    {
        public MaxioSubscriptionDto? Subscription { get; set; }
    }

    private sealed class MaxioSubscriptionDto
    {
        public int Id { get; set; }
        public string? State { get; set; }
        public long? ProductPriceInCents { get; set; }
        public DateTimeOffset? NextAssessmentAt { get; set; }
        public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
        public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
        public MaxioProduct? Product { get; set; }
        public MaxioCustomerDto? Customer { get; set; }
    }
}
