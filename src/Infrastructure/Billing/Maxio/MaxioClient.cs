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
/// Typed client for the Maxio Advanced Billing operations this application uses.
/// Every failure surfaces as a <see cref="SubscriptionBillingException"/>.
/// </summary>
public class MaxioClient
{
    public const string HttpClientName = "Maxio";

    // Maximum page size declared by the specification for this listing.
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>GET /product_families/{product_family_id}/products.json</summary>
    internal async Task<IReadOnlyList<MaxioProduct>> ListProductsForConfiguredFamilyAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var family = "handle:" + Uri.EscapeDataString(_settings.ProductFamilyHandle!);
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await SendAsync<List<ProductResponse>>(HttpMethod.Get,
                $"product_families/{family}/products.json?page={page}&per_page={PageSize}", null, cancellationToken);

            if (batch is null)
            {
                _logger.LogError("Maxio has no product family with handle {ProductFamilyHandle}. Check Maxio:ProductFamilyHandle.", _settings.ProductFamilyHandle);
                throw new SubscriptionBillingException(BillingFailure.Misconfigured, "Subscription billing is not configured correctly.");
            }

            products.AddRange(batch.Select(item => item.Product));
            if (batch.Count < PageSize) break;
        }

        return products;
    }

    /// <summary>GET /customers/lookup.json — null when no customer has the reference.</summary>
    internal async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<CustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
        return response?.Customer;
    }

    /// <summary>POST /customers.json</summary>
    internal async Task<MaxioCustomer> CreateCustomerAsync(CreateCustomer customer, CancellationToken cancellationToken)
    {
        var response = await SendAsync<CustomerResponse>(HttpMethod.Post, "customers.json",
            new CreateCustomerRequest(customer), cancellationToken);
        return response?.Customer ?? throw UnexpectedResponse();
    }

    /// <summary>GET /customers/{customer_id}/subscriptions.json</summary>
    internal async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var response = await SendAsync<List<SubscriptionResponse>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", null, cancellationToken);
        return response?.Select(item => item.Subscription).ToList() ?? throw UnexpectedResponse();
    }

    /// <summary>POST /subscriptions.json</summary>
    internal async Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken cancellationToken)
    {
        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Post, "subscriptions.json",
            new CreateSubscriptionRequest(subscription), cancellationToken);
        return response?.Subscription ?? throw UnexpectedResponse();
    }

    /// <summary>GET /site.json</summary>
    internal async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<SiteResponse>(HttpMethod.Get, "site.json", null, cancellationToken);
        return response?.Site ?? throw UnexpectedResponse();
    }

    /// <returns>The deserialized body, or default when a GET answers 404.</returns>
    private async Task<T?> SendAsync<T>(HttpMethod method, string relativePath, object? body, CancellationToken cancellationToken)
    {
        EnsureConfigured();

        using var request = new HttpRequestMessage(method, _settings.BuildUri(relativePath));
        // HTTP Basic: the API key is the username and the password is "x".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        // Query strings carry user identifiers, so only the path is logged.
        var path = relativePath.Split('?')[0];

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Path} returned {StatusCode}", method, path, (int)response.StatusCode);

            if (response.StatusCode == HttpStatusCode.NotFound && method == HttpMethod.Get)
            {
                return default;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await ToExceptionAsync(response, path, cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken)
                ?? throw UnexpectedResponse();
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Path} returned a body that could not be read", method, path);
            throw UnexpectedResponse(ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} could not be reached", method, path);
            throw Unavailable(ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} {Path} timed out", method, path);
            throw Unavailable(ex);
        }
    }

    private void EnsureConfigured()
    {
        if (!_settings.IsConfigured)
        {
            _logger.LogError("Maxio settings are incomplete. Set Maxio:ApiKey, Maxio:ProductFamilyHandle and Maxio:Subdomain (or Maxio:BaseUrl).");
            throw new SubscriptionBillingException(BillingFailure.Misconfigured, "Subscription billing is not configured.");
        }
    }

    private async Task<SubscriptionBillingException> ToExceptionAsync(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
            _logger.LogWarning("Maxio rejected {Path}: {Errors}", path, string.Join("; ", errors));
            var message = errors.Count > 0 ? string.Join(" ", errors) : "The billing provider rejected the request.";
            return new SubscriptionBillingException(BillingFailure.Rejected, message, errors);
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogError("Maxio refused the credentials ({StatusCode}). Check Maxio:ApiKey and the site settings.", status);
            return new SubscriptionBillingException(BillingFailure.Misconfigured, "Subscription billing is not configured correctly.");
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500)
        {
            _logger.LogWarning("Maxio {Path} failed with {StatusCode}", path, status);
            return Unavailable();
        }

        _logger.LogError("Maxio {Path} failed with unexpected status {StatusCode}", path, status);
        return UnexpectedResponse();
    }

    // The specification defines several error shapes ("errors" as a list, or as an object keyed by field).
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        var messages = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                Collect(errors, messages);
            }
        }
        catch (JsonException)
        {
            // A non-JSON error body carries nothing safe to show.
        }

        return messages;

        static void Collect(JsonElement element, List<string> into)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    into.Add(element.GetString()!);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Collect(item, into);
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject()) Collect(property.Value, into);
                    break;
            }
        }
    }

    private static SubscriptionBillingException Unavailable(Exception? inner = null) =>
        new(BillingFailure.Unavailable, "The billing provider is temporarily unavailable. Please try again.", innerException: inner);

    private static SubscriptionBillingException UnexpectedResponse(Exception? inner = null) =>
        new(BillingFailure.UnexpectedResponse, "The billing provider returned an unexpected response.", innerException: inner);
}
