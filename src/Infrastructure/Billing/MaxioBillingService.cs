using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBillingService : ISubscriptionBillingService
{
    private const int PerPage = 200;
    private const int MaxProductPages = 20;
    private const int MaxAttempts = 3;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _optionsAccessor;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        HttpClient httpClient,
        IOptions<MaxioOptions> optionsAccessor,
        ILogger<MaxioBillingService> logger)
    {
        _httpClient = httpClient;
        _optionsAccessor = optionsAccessor;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var options = GetValidatedOptions();
        var plans = new List<SubscriptionPlan>();
        var familyHandle = Uri.EscapeDataString(options.ProductFamilyHandle!.Trim());

        for (var page = 1; page <= MaxProductPages; page++)
        {
            var path = $"/product_families/handle:{familyHandle}/products.json?page={page}&per_page={PerPage}";
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw await CreateIntegrationExceptionAsync(response, "retrieve subscription plans", cancellationToken);
            }

            var items = await DeserializeProductListAsync(response, cancellationToken);
            if (items.Count == 0)
            {
                break;
            }

            foreach (var product in items.Select(item => item.Product).Where(product => product is not null))
            {
                if (product!.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(MapPlan(product));
            }

            if (items.Count < PerPage)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        UserBillingProfile user,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new PlanNotFoundException(planHandle.Trim());
        }

        if (plan.RequireCreditCard)
        {
            throw new PlanRequiresPaymentMethodException(plan.Handle);
        }

        var userLock = UserLocks.GetOrAdd(user.UserReference, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var subscriptionReference = BuildSubscriptionReference(user.UserReference, plan.Handle);
            var existing = await FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                return new SubscriptionEnrollmentResult(MapSubscription(existing, plan.Handle), true);
            }

            var customer = await GetOrCreateCustomerAsync(user, cancellationToken);

            var payload = new Dictionary<string, object?>
            {
                ["subscription"] = new Dictionary<string, object?>
                {
                    ["product_handle"] = plan.Handle,
                    ["customer_id"] = customer.Id,
                    ["reference"] = subscriptionReference,
                    ["payment_collection_method"] = "remittance"
                },
                ["uniqueness_token"] = DeterministicToken("maxio-subscription:v2:" + subscriptionReference)
            };

            using var response = await SendWithRetryAsync(HttpMethod.Post, "/subscriptions.json", payload, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var document = await DeserializeAsync<MaxioSubscriptionResponse>(response, cancellationToken);
                var subscription = document?.Subscription
                    ?? throw new BillingIntegrationException("Maxio Billing API returned an empty subscription response.");

                _logger.LogInformation(
                    "Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
                    subscription.Id,
                    customer.Id,
                    plan.Handle);

                return new SubscriptionEnrollmentResult(MapSubscription(subscription, plan.Handle), false);
            }

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                var existingAfterConflict = await WaitForSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (existingAfterConflict is not null)
                {
                    return new SubscriptionEnrollmentResult(MapSubscription(existingAfterConflict, plan.Handle), true);
                }

                // A previous request using the same deterministic token may have failed validation.
                // Retry once with a fresh token so a later signup attempt is not blocked for 60 minutes.
                payload["uniqueness_token"] = Guid.NewGuid().ToString();
                using var retryResponse = await SendWithRetryAsync(HttpMethod.Post, "/subscriptions.json", payload, cancellationToken);
                if (retryResponse.IsSuccessStatusCode)
                {
                    var retryDocument = await DeserializeAsync<MaxioSubscriptionResponse>(retryResponse, cancellationToken);
                    var retrySubscription = retryDocument?.Subscription
                        ?? throw new BillingIntegrationException("Maxio Billing API returned an empty subscription response.");

                    _logger.LogInformation(
                        "Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
                        retrySubscription.Id,
                        customer.Id,
                        plan.Handle);

                    return new SubscriptionEnrollmentResult(MapSubscription(retrySubscription, plan.Handle), false);
                }

                if (retryResponse.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    var existingAfterRetry = await WaitForSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                    if (existingAfterRetry is not null)
                    {
                        return new SubscriptionEnrollmentResult(MapSubscription(existingAfterRetry, plan.Handle), true);
                    }
                }

                throw await CreateIntegrationExceptionAsync(retryResponse, "create subscription", cancellationToken);
            }

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var existingAfterRace = await WaitForSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (existingAfterRace is not null)
                {
                    return new SubscriptionEnrollmentResult(MapSubscription(existingAfterRace, plan.Handle), true);
                }
            }

            throw await CreateIntegrationExceptionAsync(response, "create subscription", cancellationToken);
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(
        UserBillingProfile user,
        CancellationToken cancellationToken = default)
    {
        var customer = await FindCustomerByReferenceAsync(user.UserReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionInfo>();
        }

        var path = $"/customers/{customer.Id}/subscriptions.json?per_page={PerPage}";
        using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateIntegrationExceptionAsync(response, "list customer subscriptions", cancellationToken);
        }

        var subscriptions = await DeserializeSubscriptionListAsync(response, cancellationToken);
        return subscriptions
            .Select(item => item.Subscription)
            .Where(subscription => subscription is not null)
            .Select(subscription => MapSubscription(subscription!, null))
            .ToList();
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(
        UserBillingProfile user,
        CancellationToken cancellationToken)
    {
        var existing = await FindCustomerByReferenceAsync(user.UserReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var payload = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["first_name"] = user.FirstName,
                ["last_name"] = user.LastName,
                ["email"] = user.Email,
                ["reference"] = user.UserReference
            },
            ["uniqueness_token"] = DeterministicToken("maxio-customer:v2:" + user.UserReference)
        };

        using var response = await SendWithRetryAsync(HttpMethod.Post, "/customers.json", payload, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            var document = await DeserializeAsync<MaxioCustomerResponse>(response, cancellationToken);
            var customer = document?.Customer
                ?? throw new BillingIntegrationException("Maxio Billing API returned an empty customer response.");

            _logger.LogInformation(
                "Created Maxio customer {CustomerId} for eShopOnWeb user reference {CustomerReference}.",
                customer.Id,
                user.UserReference);

            return customer;
        }

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var existingAfterConflict = await WaitForCustomerByReferenceAsync(user.UserReference, cancellationToken);
            if (existingAfterConflict is not null)
            {
                return existingAfterConflict;
            }

            payload["uniqueness_token"] = Guid.NewGuid().ToString();
            using var retryResponse = await SendWithRetryAsync(HttpMethod.Post, "/customers.json", payload, cancellationToken);
            if (retryResponse.IsSuccessStatusCode)
            {
                var retryDocument = await DeserializeAsync<MaxioCustomerResponse>(retryResponse, cancellationToken);
                var retryCustomer = retryDocument?.Customer
                    ?? throw new BillingIntegrationException("Maxio Billing API returned an empty customer response.");

                _logger.LogInformation(
                    "Created Maxio customer {CustomerId} for eShopOnWeb user reference {CustomerReference}.",
                    retryCustomer.Id,
                    user.UserReference);

                return retryCustomer;
            }

            if (retryResponse.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var existingAfterRetry = await WaitForCustomerByReferenceAsync(user.UserReference, cancellationToken);
                if (existingAfterRetry is not null)
                {
                    return existingAfterRetry;
                }
            }

            throw await CreateIntegrationExceptionAsync(retryResponse, "create customer", cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var existingAfterRace = await WaitForCustomerByReferenceAsync(user.UserReference, cancellationToken);
            if (existingAfterRace is not null)
            {
                return existingAfterRace;
            }
        }

        throw await CreateIntegrationExceptionAsync(response, "create customer", cancellationToken);
    }

    private async Task<MaxioCustomer?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        var path = $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateIntegrationExceptionAsync(response, "look up customer by reference", cancellationToken);
        }

        var document = await DeserializeAsync<MaxioCustomerResponse>(response, cancellationToken);
        return document?.Customer;
    }

    private async Task<MaxioCustomer?> WaitForCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var customer = await FindCustomerByReferenceAsync(reference, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), cancellationToken);
        }

        return null;
    }

    private async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        var path = $"/subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateIntegrationExceptionAsync(response, "look up subscription by reference", cancellationToken);
        }

        var document = await DeserializeAsync<MaxioSubscriptionResponse>(response, cancellationToken);
        return document?.Subscription;
    }

    private async Task<MaxioSubscription?> WaitForSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var subscription = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (subscription is not null)
            {
                return subscription;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), cancellationToken);
        }

        return null;
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpMethod method,
        string pathAndQuery,
        object? body,
        CancellationToken cancellationToken)
    {
        var options = GetValidatedOptions();
        var baseUrl = GetBaseUrl(options);

        Exception? lastException = null;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(method, new Uri(baseUrl + pathAndQuery));
                var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:X"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                if (body is not null)
                {
                    var json = JsonSerializer.Serialize(body, JsonOptions);
                    request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                }

                var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (attempt < MaxAttempts && IsTransient(response.StatusCode))
                {
                    var delay = GetRetryDelay(response, attempt);
                    response.Dispose();
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                return response;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lastException = new BillingIntegrationException("Maxio Billing API request timed out.");
                if (attempt == MaxAttempts)
                {
                    throw lastException;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
            }
            catch (HttpRequestException exception)
            {
                lastException = new BillingIntegrationException(
                    "Unable to reach the Maxio Billing API.",
                    0,
                    exception);
                if (attempt == MaxAttempts)
                {
                    throw lastException;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
            }
        }

        throw lastException ?? new BillingIntegrationException("Unable to complete the Maxio Billing API request.");
    }

    private MaxioOptions GetValidatedOptions()
    {
        var options = _optionsAccessor.Value;
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new BillingConfigurationException(
                "Maxio billing is not configured. Set the Maxio:ApiKey configuration value (for example via user-secrets or MAXIO_API_KEY).");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            throw new BillingConfigurationException(
                "Maxio billing is not configured. Set the Maxio:ProductFamilyHandle configuration value (for example via user-secrets or MAXIO_DEFAULT_PRODUCT_FAMILY).");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new BillingConfigurationException(
                "Maxio billing is not configured. Set Maxio:BaseUrl or Maxio:Subdomain (for example via user-secrets or MAXIO_SITE_SUBDOMAIN).");
        }

        return options;
    }

    private static string GetBaseUrl(MaxioOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            return options.BaseUrl.Trim().TrimEnd('/');
        }

        var subdomain = options.Subdomain!.Trim().TrimEnd('.');
        return $"https://{subdomain}.chargify.com";
    }

    private async Task<List<MaxioProductItem>> DeserializeProductListAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return new List<MaxioProductItem>();
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                return JsonSerializer.Deserialize<List<MaxioProductItem>>(content, JsonOptions)
                    ?? new List<MaxioProductItem>();
            }

            var wrapper = JsonSerializer.Deserialize<MaxioProductListResponse>(content, JsonOptions);
            return wrapper?.Items ?? new List<MaxioProductItem>();
        }
        catch (JsonException exception)
        {
            throw new BillingIntegrationException(
                "Maxio Billing API returned an unexpected response payload.",
                (int)response.StatusCode,
                exception);
        }
    }

    private async Task<List<MaxioSubscriptionResponse>> DeserializeSubscriptionListAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return new List<MaxioSubscriptionResponse>();
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                return JsonSerializer.Deserialize<List<MaxioSubscriptionResponse>>(content, JsonOptions)
                    ?? new List<MaxioSubscriptionResponse>();
            }

            var wrapper = JsonSerializer.Deserialize<MaxioSubscriptionListResponse>(content, JsonOptions);
            return wrapper?.Items ?? new List<MaxioSubscriptionResponse>();
        }
        catch (JsonException exception)
        {
            throw new BillingIntegrationException(
                "Maxio Billing API returned an unexpected response payload.",
                (int)response.StatusCode,
                exception);
        }
    }

    private async Task<T?> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(content, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new BillingIntegrationException(
                "Maxio Billing API returned an unexpected response payload.",
                (int)response.StatusCode,
                exception);
        }
    }

    private static async Task<BillingIntegrationException> CreateIntegrationExceptionAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        var statusCode = (int)response.StatusCode;
        var detail = await ReadErrorDetailAsync(response, cancellationToken);
        var message = string.IsNullOrWhiteSpace(detail)
            ? $"Maxio Billing API failed to {operation} (HTTP {statusCode})."
            : $"Maxio Billing API failed to {operation} (HTTP {statusCode}): {detail}";

        return new BillingIntegrationException(message, statusCode);
    }

    private static async Task<string?> ReadErrorDetailAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    var messages = errors.EnumerateArray()
                        .Select(element => element.ValueKind == JsonValueKind.String
                            ? element.GetString()
                            : element.ToString())
                        .Where(message => !string.IsNullOrWhiteSpace(message))
                        .ToList();

                    if (messages.Count > 0)
                    {
                        return Truncate(string.Join("; ", messages), 500);
                    }
                }
                else if (errors.ValueKind == JsonValueKind.String)
                {
                    return Truncate(errors.GetString(), 500);
                }
                else if (errors.ValueKind == JsonValueKind.Object)
                {
                    return Truncate(errors.ToString(), 500);
                }
            }
        }
        catch (JsonException)
        {
            // Fall back to the raw response below.
        }

        return Truncate(content.Trim(), 500);
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        return statusCode == HttpStatusCode.TooManyRequests
            || statusCode == HttpStatusCode.InternalServerError
            || statusCode == HttpStatusCode.BadGateway
            || statusCode == HttpStatusCode.ServiceUnavailable
            || statusCode == HttpStatusCode.GatewayTimeout;
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var delay = date - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                return delay > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : delay;
            }
        }

        return TimeSpan.FromMilliseconds(500 * attempt);
    }

    private static string BuildSubscriptionReference(string userReference, string planHandle)
    {
        return $"eshop:{userReference}:{planHandle}";
    }

    private static string DeterministicToken(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, bytes.Length);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes).ToString();
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan
        {
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents ?? 0,
            Interval = product.Interval ?? 1,
            IntervalUnit = product.IntervalUnit ?? "month",
            InitialChargeInCents = product.InitialChargeInCents,
            RequireCreditCard = product.RequireCreditCard ?? false,
            Taxable = product.Taxable ?? false,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            TrialPriceInCents = product.TrialPriceInCents,
            ProductPricePointId = product.ProductPricePointId,
            ProductPricePointHandle = product.ProductPricePointHandle
        };
    }

    private static SubscriptionInfo MapSubscription(MaxioSubscription subscription, string? fallbackPlanHandle)
    {
        return new SubscriptionInfo
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? 0,
            CustomerReference = subscription.Customer?.Reference,
            Reference = subscription.Reference,
            State = subscription.State ?? string.Empty,
            PlanHandle = subscription.Product?.Handle ?? fallbackPlanHandle,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            CanceledAt = subscription.CanceledAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }
}
