using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Typed client for the Maxio Advanced Billing REST API.
///
/// Authentication is HTTP Basic with the API key as the username and "x" as the password
/// (Maxio's documented convention). Base address and the Authorization header are configured
/// on the injected <see cref="HttpClient"/> at registration time (see Program.cs).
///
/// Every endpoint and payload shape implemented here was verified against the live API and
/// the official documentation (https://developers.maxio.com).
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<MaxioProductFamilyModel>> GetProductFamiliesAsync(CancellationToken cancellationToken = default)
    {
        var response = await _httpClient.GetAsync("product_families.json", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        var envelopes = await ReadAsync<List<MaxioProductFamilyEnvelope>>(response, cancellationToken);
        return envelopes
            .Where(e => e.ProductFamily != null)
            .Select(e => e.ProductFamily!)
            .ToList();
    }

    public async Task<MaxioProductFamilyModel?> FindProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken = default)
    {
        var families = await GetProductFamiliesAsync(cancellationToken);
        return families.FirstOrDefault(f =>
            string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyList<MaxioProductModel>> GetFamilyProductsAsync(int productFamilyId, CancellationToken cancellationToken = default)
    {
        var response = await _httpClient.GetAsync($"product_families/{productFamilyId}/products.json", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        var envelopes = await ReadAsync<List<MaxioProductEnvelope>>(response, cancellationToken);
        return envelopes
            .Where(e => e.Product != null)
            .Select(e => e.Product!)
            .ToList();
    }

    public async Task<MaxioCustomerModel?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await _httpClient.GetAsync(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);

        var envelope = await ReadAsync<MaxioCustomerEnvelope>(response, cancellationToken);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomerModel> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken = default)
    {
        var payload = new MaxioCreateCustomerRequest
        {
            Customer =
            {
                FirstName = firstName,
                LastName = lastName,
                Email = email,
                Reference = reference
            }
        };

        var response = await _httpClient.PostAsJsonAsync("customers.json", payload, cancellationToken);

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Another request won the race and created the customer first: resolve it by reference.
            var errors = await ReadErrorMessagesAsync(response, cancellationToken);
            if (IsDuplicateReference(errors))
            {
                var existing = await FindCustomerByReferenceAsync(reference, cancellationToken);
                if (existing != null)
                {
                    return existing;
                }
            }

            throw new MaxioApiException(response.StatusCode, errors);
        }

        await EnsureSuccessAsync(response, cancellationToken);

        var envelope = await ReadAsync<MaxioCustomerEnvelope>(response, cancellationToken);
        if (envelope?.Customer == null)
        {
            throw new MaxioApiException(response.StatusCode, new[] { "Maxio returned an empty customer response." });
        }

        return envelope.Customer;
    }

    public async Task<MaxioSubscriptionModel?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await _httpClient.GetAsync(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);

        var envelope = await ReadAsync<MaxioSubscriptionEnvelope>(response, cancellationToken);
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscriptionModel> CreateSubscriptionAsync(string customerReference, string productHandle, string reference, CancellationToken cancellationToken = default)
    {
        var payload = new MaxioCreateSubscriptionRequest
        {
            Subscription =
            {
                CustomerReference = customerReference,
                ProductHandle = productHandle,
                Reference = reference,
                // Invoice (remittance) collection: Maxio does not require a payment method on file
                // at signup, so the hero flow works without card capture / 3-D Secure.
                PaymentCollectionMethod = "remittance"
            }
        };

        var response = await _httpClient.PostAsJsonAsync("subscriptions.json", payload, cancellationToken);

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A subscription with this reference already exists (e.g. a concurrent double-click):
            // resolve and return the existing one so the operation stays idempotent.
            var errors = await ReadErrorMessagesAsync(response, cancellationToken);
            if (IsDuplicateReference(errors))
            {
                var existing = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (existing != null)
                {
                    return existing;
                }
            }

            throw new MaxioApiException(response.StatusCode, errors);
        }

        await EnsureSuccessAsync(response, cancellationToken);

        var envelope = await ReadAsync<MaxioSubscriptionEnvelope>(response, cancellationToken);
        if (envelope?.Subscription == null)
        {
            throw new MaxioApiException(response.StatusCode, new[] { "Maxio returned an empty subscription response." });
        }

        return envelope.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscriptionModel>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var response = await _httpClient.GetAsync($"customers/{customerId}/subscriptions.json", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        var envelopes = await ReadAsync<List<MaxioSubscriptionEnvelope>>(response, cancellationToken);
        return envelopes
            .Where(e => e.Subscription != null)
            .Select(e => e.Subscription!)
            .ToList();
    }

    private static bool IsDuplicateReference(IReadOnlyList<string> errors) =>
        errors.Any(e => e.Contains("must be unique", StringComparison.OrdinalIgnoreCase));

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var errors = await ReadErrorMessagesAsync(response, cancellationToken);
        throw new MaxioApiException(response.StatusCode, errors);
    }

    private static async Task<IReadOnlyList<string>> ReadErrorMessagesAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return MaxioErrorParser.ParseErrors(body);
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
    }
}