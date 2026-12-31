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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio Advanced Billing over its HTTP API. Reads are retried on transient failures;
/// writes are sent exactly once, and callers reconcile them by reference.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    // Invoice the customer instead of charging a stored card: no payment method is captured here,
    // and Maxio refuses "automatic" collection for a paid plan without one.
    private const string RemittanceCollection = "remittance";

    private const int PageSize = 200;
    private const int ReadAttempts = 3;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioSettings _settings;
    private readonly IAppLogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, IOptions<MaxioSettings> settings, IAppLogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<ProductEnvelope>>(
                    $"/product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw new BillingException(BillingError.NotConfigured,
                    "The configured subscription product family does not exist.");

            // Subscriptions are created by handle, so a product without one cannot be offered.
            plans.AddRange(batch
                .Select(e => e.Product)
                .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(
                    p.Handle!,
                    p.Name ?? p.Handle!,
                    p.Description,
                    p.PriceInCents ?? 0,
                    p.Interval ?? 1,
                    p.IntervalUnit ?? "month",
                    p.RequireCreditCard ?? false)));

            if (batch.Count < PageSize)
            {
                return plans;
            }
        }
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var found = await GetAsync<CustomerEnvelope>(
            $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return found is null ? null : new BillingCustomer(found.Customer.Id, reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        var body = new CreateCustomerEnvelope(new CreateMaxioCustomer(
            customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        var created = await PostAsync<CustomerEnvelope>("/customers.json", body, cancellationToken);
        return new BillingCustomer(created.Customer.Id, customer.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var found = await GetAsync<List<SubscriptionEnvelope>>(
                $"/customers/{customerId}/subscriptions.json", cancellationToken)
            ?? throw new BillingException(BillingError.UnexpectedResponse, "The billing customer could not be read.");
        return found.Select(e => Map(e.Subscription)).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        var found = await GetAsync<SubscriptionEnvelope>(
            $"/subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return found is null ? null : Map(found.Subscription);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        var body = new CreateSubscriptionEnvelope(new CreateMaxioSubscription(
            planHandle, customerId, reference, RemittanceCollection));
        var created = await PostAsync<SubscriptionEnvelope>("/subscriptions.json", body, cancellationToken);
        return Map(created.Subscription);
    }

    private static CustomerSubscription Map(MaxioSubscription s) => new(
        s.Id,
        s.Customer?.Id ?? 0,
        s.Reference,
        s.State ?? "unknown",
        s.Product?.Handle ?? string.Empty,
        s.Product?.Name ?? string.Empty,
        s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        s.Currency,
        s.Product?.Interval ?? 1,
        s.Product?.IntervalUnit ?? "month",
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CreatedAt);

    /// <returns>The deserialized body, or null when Maxio answers 404.</returns>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                return await ReadAsync<T>(response, cancellationToken);
            }
            catch (BillingException ex) when (ex.Error == BillingError.Unavailable && attempt < ReadAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), cancellationToken);
            }
        }
    }

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();

        using var request = new HttpRequestMessage(method, _settings.ResolveBaseUrl() + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), Json),
                Encoding.UTF8, "application/json");
        }

        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException ||
                                   ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} request failed: {Reason}", method.Method, ex.Message);
            throw new BillingException(BillingError.Unavailable, "The billing service could not be reached.", ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw ToException(response, content);
        }

        try
        {
            return JsonSerializer.Deserialize<T>(content, Json)
                ?? throw new JsonException("The response body was empty.");
        }
        catch (JsonException ex)
        {
            _logger.LogWarning("Maxio returned an unreadable response: {Reason}", ex.Message);
            throw new BillingException(BillingError.UnexpectedResponse,
                "The billing service returned an unreadable response.", ex);
        }
    }

    private BillingException ToException(HttpResponseMessage response, string content)
    {
        var status = (int)response.StatusCode;
        var errors = ParseErrors(content);
        _logger.LogWarning("Maxio responded {Status} to {Method} {Path}: {Errors}", status,
            response.RequestMessage?.Method.Method ?? "?",
            response.RequestMessage?.RequestUri?.AbsolutePath ?? "?",
            string.Join("; ", errors));

        return status switch
        {
            401 or 403 => new BillingException(BillingError.NotConfigured, "The billing service refused our credentials."),
            409 => new BillingException(BillingError.Conflict, "This request is already being processed."),
            422 when errors.Any(e => e.StartsWith("Reference:", StringComparison.OrdinalIgnoreCase) &&
                                     e.Contains("taken", StringComparison.OrdinalIgnoreCase))
                => new BillingException(BillingError.Conflict, "This request is already being processed. Please try again."),
            422 => new BillingException(BillingError.Rejected, errors.Count > 0
                ? string.Join(" ", errors)
                : "The billing service rejected the request."),
            429 or >= 500 => new BillingException(BillingError.Unavailable, "The billing service is temporarily unavailable."),
            _ => new BillingException(BillingError.UnexpectedResponse, $"The billing service responded with status {status}.")
        };
    }

    // Maxio reports errors as {"errors": [..]} or {"errors": {"field": ..}}.
    private static List<string> ParseErrors(string content)
    {
        var messages = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    messages.AddRange(errors.EnumerateArray().Select(e => e.ToString()));
                }
                else if (errors.ValueKind == JsonValueKind.Object)
                {
                    messages.AddRange(errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}"));
                }
            }
        }
        catch (JsonException)
        {
            // Not every error response is JSON; the status code is enough to classify it.
        }

        return messages;
    }

    private void EnsureConfigured()
    {
        var problem = _settings.Validate();
        if (problem is not null)
        {
            _logger.LogWarning("Subscription billing is not configured: {Problem}", problem);
            throw new BillingException(BillingError.NotConfigured, "Subscription billing is not configured.");
        }
    }
}
