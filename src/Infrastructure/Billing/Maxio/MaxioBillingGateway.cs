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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // the most Maxio returns per page
    private const int MaxPages = 50;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;
    private SiteContract? _site;

    public MaxioBillingGateway(HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = _options.ProductFamilyHandle?.Trim();
        if (string.IsNullOrEmpty(family))
        {
            throw new BillingConfigurationException($"Set {MaxioOptions.SectionName}:ProductFamilyHandle.");
        }

        var site = await GetSiteAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(family)}/products.json?page={page}&per_page={PageSize}";
            var products = await SendAsync<List<ProductEnvelope>>(HttpMethod.Get, path, body: null, cancellationToken)
                ?? throw new BillingConfigurationException(
                    $"Maxio has no product family with handle '{family}'. Check {MaxioOptions.SectionName}:ProductFamilyHandle.");

            plans.AddRange(products
                .Select(envelope => envelope.Product)
                .OfType<ProductContract>()
                .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(
                    p.Handle!,
                    p.Name ?? p.Handle!,
                    string.IsNullOrWhiteSpace(p.Description) ? null : p.Description,
                    p.PriceInCents,
                    site.Currency!,
                    p.Interval,
                    p.IntervalUnit ?? "month",
                    p.RequireCreditCard)));

            if (products.Count < PageSize) break;
        }

        return plans;
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return envelope is null ? null : ToCustomer(envelope);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        var body = new CreateCustomerEnvelope(new CreateCustomerContract(
            customer.FirstName, customer.LastName, customer.Email, customer.Reference));

        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", body, cancellationToken)
            ?? throw UnexpectedResponse();

        return ToCustomer(envelope);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var envelopes = await SendAsync<List<SubscriptionEnvelope>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", body: null, cancellationToken)
            ?? throw UnexpectedResponse();

        var subscriptions = new List<CustomerSubscription>();
        foreach (var contract in envelopes.Select(e => e.Subscription).OfType<SubscriptionContract>())
        {
            subscriptions.Add(await ToSubscriptionAsync(contract, cancellationToken));
        }
        return subscriptions;
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        // No card is captured, so the subscription is billed by invoice. The name Maxio gives that
        // depends on the site's invoicing architecture.
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

        var body = new CreateSubscriptionEnvelope(new CreateSubscriptionContract(
            planHandle, customerId, reference, collectionMethod));

        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        var contract = envelope?.Subscription ?? throw UnexpectedResponse();

        return await ToSubscriptionAsync(contract, cancellationToken);
    }

    private async Task<SiteContract> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_site is null)
        {
            var envelope = await SendAsync<SiteEnvelope>(HttpMethod.Get, "site.json", body: null, cancellationToken);
            if (string.IsNullOrEmpty(envelope?.Site?.Currency)) throw UnexpectedResponse();
            _site = envelope.Site;
        }
        return _site;
    }

    private static BillingCustomer ToCustomer(CustomerEnvelope envelope) =>
        envelope.Customer is { Id: > 0 } customer
            ? new BillingCustomer(customer.Id, customer.Reference ?? string.Empty)
            : throw UnexpectedResponse();

    private async Task<CustomerSubscription> ToSubscriptionAsync(SubscriptionContract contract,
        CancellationToken cancellationToken)
    {
        var currency = contract.Currency ?? (await GetSiteAsync(cancellationToken)).Currency!;

        return new CustomerSubscription(
            contract.Id,
            contract.Reference,
            contract.State ?? "unknown",
            contract.Product?.Handle,
            contract.Product?.Name,
            contract.ProductPriceInCents,
            currency,
            contract.Product?.Interval,
            contract.Product?.IntervalUnit,
            contract.NextAssessmentAt,
            contract.CurrentPeriodEndsAt,
            contract.CreatedAt,
            contract.CancelAtEndOfPeriod ?? false);
    }

    /// <summary>
    /// Sends a request. Returns null when a GET finds nothing (404); every other failure throws.
    /// </summary>
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken) where T : class
    {
        if (!_options.HasCredentials)
        {
            throw new BillingConfigurationException(
                $"Set {MaxioOptions.SectionName}:ApiKey and {MaxioOptions.SectionName}:Subdomain (or BaseUrl).");
        }

        // The query string can carry a customer reference (an email address), so it is never logged.
        var resource = path.Split('?')[0];

        using var request = new HttpRequestMessage(method, new Uri(_options.GetBaseAddress(), path));
        // Basic auth: the API key is the user name and the password is "x".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey!.Trim()}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogDebug("Maxio {Method} {Resource} returned {StatusCode}.", method, resource, (int)response.StatusCode);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                    ?? throw UnexpectedResponse();
            }

            if (response.StatusCode == HttpStatusCode.NotFound && method == HttpMethod.Get) return null;

            throw await ToExceptionAsync(response, method, resource, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Resource} failed to complete.", method, resource);
            throw new BillingUnavailableException("The billing system could not be reached.", innerException: ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Method} {Resource} timed out.", method, resource);
            throw new BillingUnavailableException("The billing system did not respond in time.", innerException: ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Resource} returned a body that could not be read.", method, resource);
            throw new BillingUnavailableException("The billing system returned an unexpected response.", innerException: ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, HttpMethod method,
        string resource, CancellationToken cancellationToken)
    {
        var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        _logger.LogWarning("Maxio {Method} {Resource} failed with {StatusCode}: {Errors}",
            method, resource, (int)response.StatusCode, string.Join(" ", errors));

        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                return new BillingConfigurationException("Maxio rejected the API credentials.");

            case HttpStatusCode.UnprocessableEntity:
                return errors.Any(IsDuplicateReference)
                    ? new DuplicateBillingReferenceException(errors)
                    : new BillingRejectedException(errors);

            case HttpStatusCode.TooManyRequests:
                // Maxio asks callers to back off for minutes, so this is not retried here.
                return new BillingUnavailableException("The billing system is throttling requests.",
                    response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(2));

            default:
                return new BillingUnavailableException(
                    $"The billing system returned an error ({(int)response.StatusCode}).");
        }
    }

    // Maxio reports this as "Reference: must be unique - that value has been taken."
    private static bool IsDuplicateReference(string error) =>
        error.StartsWith("Reference", StringComparison.OrdinalIgnoreCase)
        && (error.Contains("unique", StringComparison.OrdinalIgnoreCase)
            || error.Contains("taken", StringComparison.OrdinalIgnoreCase));

    // "errors" is usually an array of strings but can also be an object keyed by field.
    private static IReadOnlyList<string> ReadErrors(string content)
    {
        var errors = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var element))
            {
                Collect(element, null, errors);
            }
        }
        catch (JsonException)
        {
            // Not every error response has a JSON body.
        }
        return errors;

        static void Collect(JsonElement element, string? field, List<string> errors)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    errors.Add(field is null ? element.GetString()! : $"{field}: {element.GetString()}");
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Collect(item, field, errors);
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject()) Collect(property.Value, property.Name, errors);
                    break;
            }
        }
    }

    private static BillingUnavailableException UnexpectedResponse() =>
        new("The billing system returned an unexpected response.");
}
