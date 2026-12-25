using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioAdvancedBillingClient : IMaxioAdvancedBillingClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioAdvancedBillingClient> _logger;

    public MaxioAdvancedBillingClient(
        HttpClient httpClient,
        Microsoft.Extensions.Options.IOptions<MaxioOptions> options,
        ILogger<MaxioAdvancedBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(
        string familyHandle,
        CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var encodedHandle = Uri.EscapeDataString(familyHandle);
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{encodedHandle}/products.json?page={page}&per_page={PageSize}";
            var pageItems = await SendAsync<MaxioProductEnvelope[]>(HttpMethod.Get, path, null, cancellationToken);
            products.AddRange(pageItems.Select(item => item.Product).OfType<MaxioProduct>());
            if (pageItems.Length < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSiteEnvelope>(HttpMethod.Get, "site.json", null, cancellationToken);
        if (string.IsNullOrWhiteSpace(response.Site?.Currency))
        {
            throw new MaxioBillingException("Maxio did not return a site currency.");
        }

        return response.Site;
    }

    public async Task<MaxioCustomerDetailsWithReference?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        // The spec documents q as a customer search for a reference. Compare the returned
        // reference exactly because q can also match names, email addresses, and organizations.
        var encodedReference = Uri.EscapeDataString(reference);
        for (var page = 1; ; page++)
        {
            var path = $"customers.json?q={encodedReference}&page={page}&per_page={PageSize}";
            var pageItems = await SendAsync<MaxioCustomerListItem[]>(HttpMethod.Get, path, null, cancellationToken);
            var match = pageItems.Select(item => item.Customer)
                .FirstOrDefault(customer => string.Equals(customer?.Reference, reference, StringComparison.Ordinal));
            if (match is not null || pageItems.Length < PageSize)
            {
                return match;
            }
        }
    }

    public async Task<MaxioCustomerDetailsWithReference> CreateCustomerAsync(
        MaxioCustomerCreate customer,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerCreateResponse>(
            HttpMethod.Post,
            "customers.json",
            new MaxioCustomerCreateEnvelope { Customer = customer },
            cancellationToken);

        return response.Customer ?? throw new MaxioBillingException("Maxio returned an empty customer response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionEnvelope[]>(
            HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json",
            null,
            cancellationToken);

        return response.Select(item => item.Subscription).OfType<MaxioSubscription>().ToArray();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioSubscriptionCreate subscription,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Post,
            "subscriptions.json",
            new MaxioSubscriptionCreateEnvelope { Subscription = subscription },
            cancellationToken);

        return response.Subscription ?? throw new MaxioBillingException("Maxio returned an empty subscription response.");
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credential = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credential);
        if (content is not null)
        {
            request.Content = JsonContent.Create(content, options: JsonOptions);
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} {Path} returned {StatusCode}.", method, path.Split('?', 2)[0], (int)response.StatusCode);
                throw new MaxioBillingException((int)response.StatusCode);
            }

            _logger.LogInformation("Maxio {Method} {Path} returned {StatusCode}.", method, path.Split('?', 2)[0], (int)response.StatusCode);

            var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
            return result ?? throw new MaxioBillingException("Maxio returned an empty response body.");
        }
        catch (HttpRequestException)
        {
            _logger.LogWarning("Maxio {Method} {Path} could not be reached.", method, path.Split('?', 2)[0]);
            throw new MaxioBillingException("Maxio could not be reached.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} {Path} timed out.", method, path.Split('?', 2)[0]);
            throw new MaxioBillingException("Maxio did not respond before the request timed out.");
        }
        catch (JsonException)
        {
            _logger.LogWarning("Maxio {Method} {Path} returned invalid JSON.", method, path.Split('?', 2)[0]);
            throw new MaxioBillingException("Maxio returned an invalid response.");
        }
    }
}

internal sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(string message) : base(message)
    {
    }

    public MaxioBillingException(int statusCode)
        : base($"Maxio API request failed with status code {statusCode}.")
    {
        StatusCode = statusCode;
    }

    public int? StatusCode { get; }
}
