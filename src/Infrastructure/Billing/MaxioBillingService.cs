using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioBillingService : ISubscriptionBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private static readonly HashSet<string> LiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "pending",
        "trialing",
        "assessing",
        "active",
        "soft_failure",
        "past_due",
        "suspended",
        "paused",
        "unpaid",
        "awaiting_signup"
    };

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new(StringComparer.Ordinal);

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingService> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var options = GetValidatedOptions();
        var familyHandle = options.ProductFamilyHandle.Trim();
        var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json";
        var products = await GetPagedResourcesAsync(path, "product", cancellationToken).ConfigureAwait(false);

        var plans = new List<SubscriptionPlan>();
        foreach (var product in products)
        {
            if (IsArchived(product))
            {
                continue;
            }

            var plan = ParsePlan(product);
            if (!string.IsNullOrWhiteSpace(plan.Handle))
            {
                plans.Add(plan);
            }
        }

        return plans;
    }

    public async Task<SubscribeResult> SubscribeAsync(
        SubscriptionUser user,
        string planHandle,
        string? idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(user.UserId))
        {
            throw new SubscriptionRequestException("A valid authenticated user is required.");
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionRequestException("A plan handle is required.");
        }

        planHandle = planHandle.Trim();

        var plans = await GetAvailablePlansAsync(cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionRequestException($"Subscription plan '{planHandle}' is not available.");
        }

        var userLock = UserLocks.GetOrAdd(user.UserId, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var customer = await FindOrCreateCustomerAsync(user, cancellationToken).ConfigureAwait(false);

            var existingSubscriptions = await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
            var existing = FindLiveSubscription(existingSubscriptions, plan.Handle);
            if (existing is not null)
            {
                return new SubscribeResult(existing, false);
            }

            var tokenSeed = string.IsNullOrWhiteSpace(idempotencyKey)
                ? $"eshop-subscription:{user.UserId}:{plan.Handle.ToLowerInvariant()}"
                : $"eshop-subscription:{user.UserId}:{plan.Handle.ToLowerInvariant()}:{idempotencyKey}";
            var uniquenessToken = ComputeDeterministicToken(tokenSeed);

            try
            {
                var created = await CreateSubscriptionAsync(
                    customer.Id,
                    plan.Handle,
                    plan.RequireCreditCard,
                    uniquenessToken,
                    cancellationToken).ConfigureAwait(false);
                return new SubscribeResult(created, true);
            }
            catch (MaxioBillingException ex) when (ex.StatusCode == 409)
            {
                var refreshed = await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
                var duplicate = FindLiveSubscription(refreshed, plan.Handle);
                if (duplicate is not null)
                {
                    return new SubscribeResult(duplicate, false);
                }

                if (!string.IsNullOrWhiteSpace(idempotencyKey))
                {
                    throw;
                }

                var retried = await CreateSubscriptionAsync(
                    customer.Id,
                    plan.Handle,
                    plan.RequireCreditCard,
                    Guid.NewGuid().ToString("N"),
                    cancellationToken).ConfigureAwait(false);
                return new SubscribeResult(retried, true);
            }
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<UserSubscriptionsResult> GetUserSubscriptionsAsync(
        SubscriptionUser user,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(user.UserId))
        {
            throw new SubscriptionRequestException("A valid authenticated user is required.");
        }

        var customer = await FindCustomerByReferenceAsync(user.UserId, cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            return new UserSubscriptionsResult(null, Array.Empty<BillingSubscription>());
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        return new UserSubscriptionsResult(customer, subscriptions);
    }

    private async Task<BillingCustomer> FindOrCreateCustomerAsync(SubscriptionUser user, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerByReferenceAsync(user.UserId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var uniquenessToken = ComputeDeterministicToken($"eshop-customer:{user.UserId}");
        try
        {
            return await CreateCustomerAsync(user, uniquenessToken, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioBillingException ex) when (ex.StatusCode == 409 || ex.StatusCode == 422)
        {
            var createdByAnotherRequest = await FindCustomerByReferenceAsync(user.UserId, cancellationToken).ConfigureAwait(false);
            if (createdByAnotherRequest is not null)
            {
                return createdByAnotherRequest;
            }

            throw;
        }
    }

    private async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw BuildException(response.StatusCode, body);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty("customer", out var customerElement) &&
            customerElement.ValueKind == JsonValueKind.Object)
        {
            return ParseCustomer(customerElement);
        }

        return null;
    }

    private async Task<BillingCustomer> CreateCustomerAsync(
        SubscriptionUser user,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["first_name"] = string.IsNullOrWhiteSpace(user.FirstName) ? "eShopOnWeb" : user.FirstName,
                ["last_name"] = string.IsNullOrWhiteSpace(user.LastName) ? "Customer" : user.LastName,
                ["email"] = user.Email,
                ["reference"] = user.UserId
            },
            ["uniqueness_token"] = uniquenessToken
        };

        using var response = await SendAsync(HttpMethod.Post, "customers.json", payload, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw BuildException(response.StatusCode, body);
        }

        using var document = JsonDocument.Parse(body);
        if (document.RootElement.TryGetProperty("customer", out var customerElement) &&
            customerElement.ValueKind == JsonValueKind.Object)
        {
            return ParseCustomer(customerElement);
        }

        throw new MaxioBillingException(
            "Maxio billing API returned an invalid customer response.",
            (int)response.StatusCode,
            responseBody: body);
    }

    private async Task<List<BillingSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json";
        var subscriptions = await GetPagedResourcesAsync(path, "subscription", cancellationToken).ConfigureAwait(false);
        return subscriptions.Select(ParseSubscription).ToList();
    }

    private async Task<BillingSubscription> CreateSubscriptionAsync(
        long customerId,
        string productHandle,
        bool requireCreditCard,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var collectionMethods = requireCreditCard
            ? new string?[] { null }
            : new string?[] { "remittance", "invoice" };

        MaxioBillingException? lastException = null;
        for (var index = 0; index < collectionMethods.Length; index++)
        {
            var collectionMethod = collectionMethods[index];
            var subscription = new Dictionary<string, object?>
            {
                ["product_handle"] = productHandle,
                ["customer_id"] = customerId
            };
            if (collectionMethod is not null)
            {
                subscription["payment_collection_method"] = collectionMethod;
            }

            var payload = new Dictionary<string, object?>
            {
                ["subscription"] = subscription,
                ["uniqueness_token"] = uniquenessToken
            };

            using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", payload, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("subscription", out var subscriptionElement) &&
                    subscriptionElement.ValueKind == JsonValueKind.Object)
                {
                    return ParseSubscription(subscriptionElement);
                }

                throw new MaxioBillingException(
                    "Maxio billing API returned an invalid subscription response.",
                    (int)response.StatusCode,
                    responseBody: body);
            }

            var exception = BuildException(response.StatusCode, body);
            lastException = exception;

            var hasLegacyFallback = index < collectionMethods.Length - 1;
            if (!hasLegacyFallback || !ShouldTryInvoiceCollectionMethod(exception))
            {
                throw exception;
            }
        }

        throw lastException ?? new MaxioBillingException(
            "Maxio billing API could not create the subscription.",
            (int)HttpStatusCode.BadGateway);
    }

    private static bool ShouldTryInvoiceCollectionMethod(MaxioBillingException exception)
    {
        if (exception.StatusCode != (int)HttpStatusCode.UnprocessableEntity)
        {
            return false;
        }

        return exception.Message.Contains("collection", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("remittance", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("invoice", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<List<JsonElement>> GetPagedResourcesAsync(
        string resourcePath,
        string resourceProperty,
        CancellationToken cancellationToken)
    {
        var results = new List<JsonElement>();
        var separator = resourcePath.Contains('?', StringComparison.Ordinal) ? "&" : "?";

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"{resourcePath}{separator}page={page}&per_page={PageSize}";
            using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw BuildException(response.StatusCode, body);
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                break;
            }

            using var document = JsonDocument.Parse(body);
            var rawItems = EnumerateResourceItems(document.RootElement, resourceProperty, results);
            if (rawItems < PageSize)
            {
                break;
            }
        }

        return results;
    }

    private static int EnumerateResourceItems(JsonElement root, string resourceProperty, List<JsonElement> results)
    {
        JsonElement array = default;
        var found = false;

        if (root.ValueKind == JsonValueKind.Array)
        {
            array = root;
            found = true;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 root.TryGetProperty("items", out var items) &&
                 items.ValueKind == JsonValueKind.Array)
        {
            array = items;
            found = true;
        }

        if (!found)
        {
            return 0;
        }

        var count = 0;
        foreach (var item in array.EnumerateArray())
        {
            count++;
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty(resourceProperty, out var resource) &&
                resource.ValueKind == JsonValueKind.Object)
            {
                results.Add(resource.Clone());
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                results.Add(item.Clone());
            }
        }

        return count;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken cancellationToken)
    {
        var options = GetValidatedOptions();
        var baseUri = new Uri(options.ResolveBaseUrl(), UriKind.Absolute);
        var requestUri = new Uri(baseUri, relativePath);

        using var request = new HttpRequestMessage(method, requestUri);
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:X"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (payload is not null)
        {
            var json = JsonSerializer.Serialize(payload);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        _logger.LogDebug("Calling Maxio billing API {Method} {Path}", method, relativePath);

        try
        {
            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioBillingException(
                "The Maxio billing API request timed out.",
                (int)HttpStatusCode.GatewayTimeout,
                innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioBillingException(
                "Unable to reach the Maxio billing API.",
                (int)HttpStatusCode.BadGateway,
                innerException: ex);
        }
    }

    private MaxioOptions GetValidatedOptions()
    {
        var options = _options.Value;
        options.EnsureConfigured();
        return options;
    }

    private static BillingSubscription? FindLiveSubscription(
        IEnumerable<BillingSubscription> subscriptions,
        string planHandle)
    {
        return subscriptions.FirstOrDefault(s =>
            !string.IsNullOrWhiteSpace(s.State) &&
            LiveStates.Contains(s.State) &&
            string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));
    }

    private static MaxioBillingException BuildException(HttpStatusCode statusCode, string body)
    {
        var errors = ExtractErrors(body);
        var message = errors.Count > 0
            ? $"Maxio billing API request failed ({(int)statusCode}): {string.Join("; ", errors)}"
            : $"Maxio billing API request failed with status {(int)statusCode}.";

        return new MaxioBillingException(message, (int)statusCode, errors, body);
    }

    private static List<string> ExtractErrors(string body)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return errors;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                CollectErrors(errorsElement, errors);
            }
        }
        catch (JsonException)
        {
        }

        return errors;
    }

    private static void CollectErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    errors.Add(value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrors(item, errors);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var message = property.Value.GetString();
                        errors.Add(string.IsNullOrWhiteSpace(message)
                            ? property.Name
                            : $"{property.Name}: {message}");
                    }
                    else
                    {
                        CollectErrors(property.Value, errors);
                    }
                }
                break;
        }
    }

    private static SubscriptionPlan ParsePlan(JsonElement product)
    {
        return new SubscriptionPlan(
            GetString(product, "handle") ?? string.Empty,
            GetString(product, "name") ?? string.Empty,
            GetString(product, "description"),
            GetInt64(product, "price_in_cents") ?? 0,
            (int)(GetInt64(product, "interval") ?? 0),
            GetString(product, "interval_unit") ?? string.Empty,
            GetBool(product, "require_credit_card") ?? false,
            GetBool(product, "taxable") ?? false,
            GetNullableInt(product, "trial_interval"),
            GetString(product, "trial_interval_unit"),
            GetNullableInt64(product, "initial_charge_in_cents"));
    }

    private static BillingSubscription ParseSubscription(JsonElement subscription)
    {
        var product = TryGetObject(subscription, "product");
        var customer = TryGetObject(subscription, "customer");

        return new BillingSubscription(
            GetInt64(subscription, "id") ?? 0,
            GetString(subscription, "state") ?? string.Empty,
            product.HasValue ? GetString(product.Value, "handle") : null,
            product.HasValue ? GetString(product.Value, "name") : null,
            GetInt64(subscription, "product_price_in_cents")
                ?? (product.HasValue ? GetInt64(product.Value, "price_in_cents") : null)
                ?? 0,
            product.HasValue ? GetNullableInt(product.Value, "interval") : null,
            product.HasValue ? GetString(product.Value, "interval_unit") : null,
            GetDateTimeOffset(subscription, "current_period_ends_at"),
            GetDateTimeOffset(subscription, "next_assessment_at"),
            GetDateTimeOffset(subscription, "activated_at"),
            GetDateTimeOffset(subscription, "created_at"),
            customer.HasValue ? GetNullableInt64(customer.Value, "id") : GetNullableInt64(subscription, "customer_id"));
    }

    private static BillingCustomer ParseCustomer(JsonElement customer)
    {
        return new BillingCustomer(
            GetInt64(customer, "id") ?? 0,
            GetString(customer, "first_name") ?? string.Empty,
            GetString(customer, "last_name") ?? string.Empty,
            GetString(customer, "email") ?? string.Empty,
            GetString(customer, "reference"));
    }

    private static bool IsArchived(JsonElement product)
    {
        return product.TryGetProperty("archived_at", out var archivedAt) &&
               archivedAt.ValueKind != JsonValueKind.Null &&
               archivedAt.ValueKind != JsonValueKind.Undefined;
    }

    private static JsonElement? TryGetObject(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.Object)
        {
            return value;
        }

        return null;
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static long? GetInt64(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static long? GetNullableInt64(JsonElement element, string propertyName) => GetInt64(element, propertyName);

    private static int? GetNullableInt(JsonElement element, string propertyName)
    {
        var value = GetInt64(element, propertyName);
        return value.HasValue ? (int)value.Value : null;
    }

    private static bool? GetBool(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    private static DateTimeOffset? GetDateTimeOffset(JsonElement element, string propertyName)
    {
        var value = GetString(element, propertyName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string ComputeDeterministicToken(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
