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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio Advanced Billing client, written against the OpenAPI specification in <c>maxio-spec/</c>.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    // Sign-up collects no card, so automatic collection would be refused for any paid plan.
    // Remittance bills the customer by invoice instead (components/schemas/Collection-Method.yaml).
    private const string CollectionMethod = "remittance";

    // The largest page the specification allows for these listings.
    private const int PageSize = 200;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    // GET /product_families/{product_family_id}/products.json
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!.Trim());
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}";
            using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogError("Maxio has no product family with handle {ProductFamilyHandle}.",
                    _options.ProductFamilyHandle);
                throw new BillingNotConfiguredException("The configured product family does not exist.");
            }

            var products = await ReadAsync<List<ProductResponse>>(response, cancellationToken);
            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p!.Handle!, p.Name ?? p.Handle!, p.Description,
                    p.PriceInCents, p.Interval, p.IntervalUnit ?? "month", p.RequireCreditCard)));

            if (products.Count < PageSize) return plans;
        }
    }

    // GET /customers/lookup.json
    public async Task<BillingCustomer?> FindCustomerAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;

        var body = await ReadAsync<CustomerResponse>(response, cancellationToken);
        return ToCustomer(body.Customer);
    }

    // POST /customers.json
    public async Task<BillingCustomer> CreateCustomerAsync(string reference, string firstName, string lastName,
        string email, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new CreateCustomerRequest(new CreateCustomer(firstName, lastName, email, reference));
        using var response = await SendAsync(HttpMethod.Post, "customers.json", request, cancellationToken);

        var body = await ReadAsync<CustomerResponse>(response, cancellationToken);
        return ToCustomer(body.Customer);
    }

    // GET /customers/{customer_id}/subscriptions.json
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        using var response = await SendAsync(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null,
            cancellationToken);

        var body = await ReadAsync<List<SubscriptionResponse>>(response, cancellationToken);
        return body.Where(s => s.Subscription is not null).Select(s => ToSubscription(s.Subscription!)).ToList();
    }

    // POST /subscriptions.json
    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new CreateSubscriptionRequest(
            new CreateSubscription(planHandle, customerId, reference, CollectionMethod));
        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", request, cancellationToken);

        var body = await ReadAsync<SubscriptionResponse>(response, cancellationToken);
        return body.Subscription is null
            ? throw new BillingException("The billing service returned no subscription.")
            : ToSubscription(body.Subscription);
    }

    private void EnsureConfigured()
    {
        var missing = _options.MissingSettings();
        if (missing.Length > 0)
        {
            _logger.LogError("Subscription billing is not configured. Missing: {Settings}",
                string.Join(", ", missing));
            throw new BillingNotConfiguredException("Subscription billing is not configured.");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);

        // BasicAuth: the API key is the user name and the password is "x".
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey!.Trim()}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        }

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} request failed in transit.", method);
            throw new BillingUnavailableException("The billing service could not be reached.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} request timed out.", method);
            throw new BillingUnavailableException("The billing service did not respond in time.", ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await ToExceptionAsync(response, cancellationToken);
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new BillingException("The billing service returned an empty response.");
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio returned a response that does not match the specification.");
            throw new BillingException("The billing service returned an unreadable response.", ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var errors = await ReadErrorsAsync(response, cancellationToken);
        _logger.LogWarning("Maxio responded {StatusCode} to {Method}: {Errors}",
            status, response.RequestMessage?.Method, string.Join(" ", errors));

        return status switch
        {
            422 => new BillingRejectedException(errors),
            408 or 429 or >= 500 => new BillingUnavailableException("The billing service is temporarily unavailable."),
            401 or 403 => new BillingException("The billing service refused the application's credentials."),
            _ => new BillingException($"The billing service returned an unexpected status ({status}).")
        };
    }

    // The error models put "errors" as a list of strings or as an object of field messages
    // (components/schemas/errors/).
    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToList(),
                _ => new List<string> { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static BillingCustomer ToCustomer(MaxioCustomer? customer) =>
        customer is null
            ? throw new BillingException("The billing service returned no customer.")
            : new BillingCustomer(customer.Id, customer.Reference);

    private static CustomerSubscription ToSubscription(MaxioSubscription s) => new(
        s.Id,
        s.State ?? "unknown",
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit,
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CreatedAt,
        s.PaymentCollectionMethod,
        s.Reference);
}
