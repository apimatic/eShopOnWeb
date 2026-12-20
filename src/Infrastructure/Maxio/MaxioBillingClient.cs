using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Plain-HTTP client for the Maxio Advanced Billing API. Verified against the
/// official developer portal: Basic auth (API key as user, "X" as password),
/// https://{subdomain}.chargify.com base URI, and the endpoints used below.
/// </summary>
public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private const int MaxPageSize = 200;
    private const int MaxPages = 20;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient http, IOptions<MaxioOptions> options, IAppLogger<MaxioBillingClient> logger)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        MaxioServiceCollectionExtensions.ValidateOptions(_options);
    }

    public async Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyPath = Uri.EscapeDataString("handle:" + _options.ProductFamilyHandle);
        var plans = new List<MaxioPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var url = $"product_families/{familyPath}/products.json?per_page={MaxPageSize}&page={page}";
            var pageOfProducts = await GetJsonAsync<List<ProductEnvelope>>(url, cancellationToken);
            if (pageOfProducts == null || pageOfProducts.Count == 0)
            {
                break;
            }

            plans.AddRange(pageOfProducts
                .Where(item => item.Product != null &&
                               !string.IsNullOrWhiteSpace(item.Product.Handle) &&
                               !string.IsNullOrWhiteSpace(item.Product.Name) &&
                               string.IsNullOrWhiteSpace(item.Product.ArchivedAt))
                .Select(item => new MaxioPlan
                {
                    Handle = item.Product!.Handle!,
                    Name = item.Product.Name!,
                    Description = item.Product.Description,
                    PriceInCents = item.Product.PriceInCents ?? 0,
                    Interval = item.Product.Interval ?? 0,
                    IntervalUnit = item.Product.IntervalUnit ?? string.Empty,
                    ProductFamilyHandle = item.Product.ProductFamily?.Handle,
                }));

            if (pageOfProducts.Count < MaxPageSize)
            {
                break;
            }
        }

        return plans.AsReadOnly();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var url = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(HttpMethod.Get, url, null, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "customer lookup", cancellationToken);
        var envelope = await ReadJsonAsync<CustomerEnvelope>(response, cancellationToken);
        return ToCustomer(envelope?.Customer);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomer customer, CancellationToken cancellationToken = default)
    {
        var email = customer.Email;
        var localPart = email?.Split('@', 2)[0];

        var payload = new CreateCustomerPayload
        {
            Customer = new CustomerCreateWire
            {
                // Maxio requires both names. Identity only carries an email, so
                // derive a benign display name from the email's local part.
                FirstName = string.IsNullOrWhiteSpace(localPart) ? "eShopOnWeb" : Truncate(localPart!, 60),
                LastName = "Subscriber",
                Email = email,
                Reference = customer.Reference,
            },
        };

        var envelope = await PostJsonAsync<CustomerEnvelope>("customers.json", payload, "create customer", cancellationToken);
        return ToCustomer(envelope?.Customer)
               ?? throw new MaxioApiException(502, new[] { "Maxio did not return a customer." });
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var envelopeList = await GetJsonAsync<List<SubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);

        return (envelopeList ?? new List<SubscriptionEnvelope>())
            .Where(item => item.Subscription != null)
            .Select(item => ToSubscription(item.Subscription!))
            .ToList()
            .AsReadOnly();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscriptionCommand command,
        CancellationToken cancellationToken = default)
    {
        var payload = new CreateSubscriptionPayload
        {
            Subscription = new SubscriptionCreateWire
            {
                CustomerId = command.CustomerId,
                ProductHandle = command.ProductHandle,
                Reference = command.SubscriptionReference,
                PaymentCollectionMethod = command.PaymentCollectionMethod,
            },
            UniquenessToken = command.UniquenessToken,
        };

        var envelope = await PostJsonAsync<SubscriptionEnvelope>(
            "subscriptions.json", payload, "create subscription", cancellationToken);

        var subscription = envelope?.Subscription;
        if (subscription == null)
        {
            throw new MaxioApiException(502, new[] { "Maxio did not return a subscription." });
        }

        return ToSubscription(subscription);
    }

    private async Task<T?> GetJsonAsync<T>(string url, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, url, null, cancellationToken);
        await EnsureSuccessAsync(response, $"GET {url.Split('?')[0]}", cancellationToken);
        return await ReadJsonAsync<T>(response, cancellationToken);
    }

    private async Task<T?> PostJsonAsync<T>(string url, object payload, string operation, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        using var response = await SendAsync(
            HttpMethod.Post,
            url,
            new StringContent(json, Encoding.UTF8, "application/json"),
            cancellationToken);

        await EnsureSuccessAsync(response, operation, cancellationToken);
        return await ReadJsonAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string url,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        if (content != null)
        {
            request.Content = content;
        }

        _logger.LogInformation("Maxio request: {Method} {Path}", method, url.Split('?')[0]);
        return await _http.SendAsync(request, cancellationToken);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                var errorResponse = JsonSerializer.Deserialize<MaxioErrorResponse>(body, JsonOptions);
                if (errorResponse?.Errors != null)
                {
                    errors.AddRange(errorResponse.Errors.Where(e => !string.IsNullOrWhiteSpace(e)));
                }
            }
            catch (JsonException)
            {
                // Non-JSON error bodies are not useful to expose to callers.
            }
        }

        throw new MaxioApiException(
            (int)response.StatusCode,
            errors,
            $"Maxio {operation} failed with status {(int)response.StatusCode}.");
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
    }

    private static MaxioCustomer? ToCustomer(CustomerWire? wire) =>
        wire == null ? null : new MaxioCustomer
        {
            Id = wire.Id,
            Reference = wire.Reference ?? string.Empty,
            Email = wire.Email,
        };

    private static MaxioSubscription ToSubscription(SubscriptionWire wire) => new()
    {
        Id = wire.Id,
        State = wire.State ?? string.Empty,
        Reference = wire.Reference,
        CustomerId = wire.Customer?.Id ?? 0,
        PlanHandle = wire.Product?.Handle,
        PlanName = wire.Product?.Name,
        PriceInCents = wire.ProductPriceInCents ?? wire.Product?.PriceInCents ?? 0,
        NextBillingAt = ParseDate(wire.NextAssessmentAt),
        PeriodEndsAt = ParseDate(wire.CurrentPeriodEndsAt),
        PaymentCollectionMethod = wire.PaymentCollectionMethod,
    };

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
