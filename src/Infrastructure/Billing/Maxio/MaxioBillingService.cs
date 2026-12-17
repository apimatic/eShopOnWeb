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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public class MaxioBillingService : IMaxioBillingService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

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

    public async Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var config = GetConfiguration(requireProductFamilyHandle: true);
        var handle = Uri.EscapeDataString(config.ProductFamilyHandle);
        var plans = new List<MaxioPlan>();
        const int perPage = 100;
        var page = 1;

        while (true)
        {
            var path = $"product_families/handle:{handle}/products.json?page={page}&per_page={perPage}";
            var batch = await SendAsync<List<ProductEnvelope>>(
                config,
                HttpMethod.Get,
                path,
                body: null,
                notFoundIsNull: false,
                cancellationToken);

            if (batch is null || batch.Count == 0)
            {
                break;
            }

            foreach (var envelope in batch)
            {
                if (envelope.Product is not null)
                {
                    plans.Add(MapPlan(envelope.Product));
                }
            }

            if (batch.Count < perPage)
            {
                break;
            }

            page++;
        }

        return plans;
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var config = GetConfiguration(requireProductFamilyHandle: false);
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<CustomerEnvelope>(
            config,
            HttpMethod.Get,
            path,
            body: null,
            notFoundIsNull: true,
            cancellationToken);

        return envelope?.Customer is null ? null : MapCustomer(envelope.Customer);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCreateCustomerRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = GetConfiguration(requireProductFamilyHandle: false);
        var body = new CreateCustomerRequestJson
        {
            Customer = new CustomerJson
            {
                FirstName = request.FirstName,
                LastName = request.LastName,
                Email = request.Email,
                Reference = request.Reference,
                Organization = request.Organization
            }
        };

        var envelope = await SendAsync<CustomerEnvelope>(
            config,
            HttpMethod.Post,
            "customers.json",
            body,
            notFoundIsNull: false,
            cancellationToken);

        if (envelope?.Customer is null)
        {
            throw new MaxioApiException(null, "Maxio returned an empty customer response.");
        }

        return MapCustomer(envelope.Customer);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        var config = GetConfiguration(requireProductFamilyHandle: false);
        var path = $"customers/{customerId}/subscriptions.json";
        var envelopes = await SendAsync<List<SubscriptionEnvelope>>(
            config,
            HttpMethod.Get,
            path,
            body: null,
            notFoundIsNull: false,
            cancellationToken);

        return envelopes?
            .Where(envelope => envelope.Subscription is not null)
            .Select(envelope => MapSubscription(envelope.Subscription!))
            .ToList()
            ?? (IReadOnlyList<MaxioSubscription>)Array.Empty<MaxioSubscription>();
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var config = GetConfiguration(requireProductFamilyHandle: false);
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<SubscriptionEnvelope>(
            config,
            HttpMethod.Get,
            path,
            body: null,
            notFoundIsNull: true,
            cancellationToken);

        return envelope?.Subscription is null ? null : MapSubscription(envelope.Subscription);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = GetConfiguration(requireProductFamilyHandle: false);
        var body = new CreateSubscriptionRequestJson
        {
            Subscription = new CreateSubscriptionJson
            {
                ProductHandle = request.ProductHandle,
                CustomerId = request.CustomerId,
                Reference = request.Reference,
                PaymentCollectionMethod = request.PaymentCollectionMethod
            }
        };

        var envelope = await SendAsync<SubscriptionEnvelope>(
            config,
            HttpMethod.Post,
            "subscriptions.json",
            body,
            notFoundIsNull: false,
            cancellationToken);

        if (envelope?.Subscription is null)
        {
            throw new MaxioApiException(null, "Maxio returned an empty subscription response.");
        }

        return MapSubscription(envelope.Subscription);
    }

    private MaxioRuntimeConfiguration GetConfiguration(bool requireProductFamilyHandle)
    {
        var options = _options.Value;
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey is not configured.");
        }

        if (requireProductFamilyHandle && string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var baseUri = options.ResolveBaseUri();
        return new MaxioRuntimeConfiguration(
            baseUri,
            options.ApiKey.Trim(),
            options.ProductFamilyHandle?.Trim() ?? string.Empty);
    }

    private async Task<T?> SendAsync<T>(
        MaxioRuntimeConfiguration config,
        HttpMethod method,
        string relativePath,
        object? body,
        bool notFoundIsNull,
        CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(method, new Uri(config.BaseUri, relativePath));
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{config.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException(null, "The Maxio API request timed out.", innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException(null, $"The Maxio API request failed: {ex.Message}", innerException: ex);
        }

        using (response)
        {
            var content = response.Content is null
                ? null
                : await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                if (string.IsNullOrWhiteSpace(content))
                {
                    return null;
                }

                return JsonSerializer.Deserialize<T>(content, JsonOptions);
            }

            if (response.StatusCode == HttpStatusCode.NotFound && notFoundIsNull)
            {
                return null;
            }

            var errors = TryReadErrors(content);
            _logger.LogWarning(
                "Maxio API {Method} failed with status {StatusCode}.",
                method.Method,
                (int)response.StatusCode);

            var message = errors.Count > 0
                ? string.Join(" ", errors)
                : $"Maxio API request failed with status {(int)response.StatusCode} ({response.ReasonPhrase}).";

            throw new MaxioApiException((int)response.StatusCode, message, errors);
        }
    }

    private static List<string> TryReadErrors(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new List<string>();
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<ErrorEnvelope>(content, JsonOptions);
            if (envelope?.Errors is { Count: > 0 })
            {
                return envelope.Errors.Where(error => !string.IsNullOrWhiteSpace(error)).ToList();
            }
        }
        catch (JsonException)
        {
            // Fall through to a generic error message.
        }

        return new List<string>();
    }

    private static MaxioPlan MapPlan(ProductJson product)
    {
        return new MaxioPlan(
            product.Id,
            product.Handle ?? string.Empty,
            product.Name ?? string.Empty,
            product.Description,
            product.PriceInCents,
            product.Interval,
            product.IntervalUnit ?? string.Empty,
            product.RequireCreditCard,
            product.ArchivedAt);
    }

    private static MaxioCustomer MapCustomer(CustomerJson customer)
    {
        return new MaxioCustomer(
            customer.Id,
            customer.Reference,
            customer.FirstName,
            customer.LastName,
            customer.Email);
    }

    private static MaxioSubscription MapSubscription(SubscriptionJson subscription)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents;
        return new MaxioSubscription(
            subscription.Id ?? 0,
            subscription.Reference,
            subscription.State,
            subscription.PaymentCollectionMethod,
            priceInCents,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt,
            subscription.ActivatedAt,
            subscription.Customer?.Id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.Currency);
    }

    private sealed record MaxioRuntimeConfiguration(
        Uri BaseUri,
        string ApiKey,
        string ProductFamilyHandle);
}
