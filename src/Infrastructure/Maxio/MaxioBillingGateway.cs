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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> backed by the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private const int MaxReadAttempts = 3;
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await GetAsync<List<ProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken);
            if (products is null)
            {
                _logger.LogError("Maxio has no product family with handle {ProductFamilyHandle}.", _options.ProductFamilyHandle);
                throw new BillingUnavailableException();
            }

            // Plans are addressed by handle, because Maxio ids differ between sites and re-seeds.
            plans.AddRange(products.Select(p => p.Product)
                .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p.Handle!, p.Name, p.Description, p.PriceInCents,
                    p.Interval, p.IntervalUnit, p.RequireCreditCard)));

            if (products.Count < PageSize) break;
        }

        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var found = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return found is null ? null : new BillingCustomer(found.Customer.Id, found.Customer.Reference ?? reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        // eShopOnWeb accounts carry no personal name, which Maxio requires.
        var at = subscriber.Email.IndexOf('@');
        var firstName = at > 0 ? subscriber.Email[..at] : subscriber.Email;

        var body = new CreateCustomerEnvelope(
            new CreateCustomerContract(firstName, "(eShopOnWeb)", subscriber.Email, subscriber.Reference));
        var created = await PostAsync<CustomerEnvelope>("customers.json", body, cancellationToken);
        return new BillingCustomer(created.Customer.Id, created.Customer.Reference ?? subscriber.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var subscriptions = await GetAsync<List<SubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);

        // The site may bill for other things too; only the configured catalog belongs to the shop.
        return (subscriptions ?? new List<SubscriptionEnvelope>())
            .Select(s => s.Subscription)
            .Where(s => string.Equals(s.Product?.ProductFamily?.Handle, _options.ProductFamilyHandle,
                StringComparison.OrdinalIgnoreCase))
            .Select(ToDomain)
            .ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var found = await GetAsync<SubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return found is null ? null : ToDomain(found.Subscription);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = new CreateSubscriptionEnvelope(new CreateSubscriptionContract(
            planHandle, customerId, reference, _options.PaymentCollectionMethod));
        var created = await PostAsync<SubscriptionEnvelope>("subscriptions.json", body, cancellationToken);

        _logger.LogInformation("Created Maxio subscription {SubscriptionId} to plan {PlanHandle} for customer {CustomerId}.",
            created.Subscription.Id, planHandle, customerId);
        return ToDomain(created.Subscription);
    }

    private static CustomerSubscription ToDomain(SubscriptionContract s) => new(
        s.Id,
        s.Reference,
        s.State,
        s.Product?.Handle ?? string.Empty,
        s.Product?.Name ?? string.Empty,
        s.ProductPriceInCents,
        s.Currency,
        s.Product?.Interval ?? 0,
        s.Product?.IntervalUnit ?? string.Empty,
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CreatedAt,
        s.PaymentCollectionMethod);

    private void EnsureConfigured()
    {
        if (!_options.IsConfigured)
        {
            _logger.LogError("Maxio is not configured. Set Maxio:ApiKey, Maxio:ProductFamilyHandle and Maxio:Subdomain (or Maxio:BaseUrl).");
            throw new BillingNotConfiguredException();
        }
    }

    /// <summary>Returns null on 404. Reads are safe to repeat, so transient failures are retried.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;

                if ((int)response.StatusCode < 500)
                {
                    // A rejected read is never the shopper's fault (bad settings, blocked account).
                    if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                    {
                        _logger.LogError("Maxio refused a read: {Errors}", string.Join(" ", await ReadErrorsAsync(response, cancellationToken)));
                        throw new BillingUnavailableException();
                    }
                    await EnsureSuccessAsync(response, path, cancellationToken);
                    return await ReadAsync<T>(response, cancellationToken);
                }

                if (attempt >= MaxReadAttempts) await EnsureSuccessAsync(response, path, cancellationToken);
            }
            catch (BillingUnavailableException ex) when (ex.InnerException is not null && attempt < MaxReadAttempts)
            {
                // Network error or timeout.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
        }
    }

    /// <summary>Writes are never retried here: the caller reconciles an unknown outcome by reading.</summary>
    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken);
        await EnsureSuccessAsync(response, path, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        // Maxio uses Basic auth with the API key as user name and "X" as password.
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // Query strings hold customer references (e-mail addresses), so they are not logged.
            _logger.LogWarning(ex, "Maxio {Method} {Path} failed.", method, WithoutQuery(path));
            throw new BillingUnavailableException(innerException: ex);
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;

        var status = response.StatusCode;
        var errors = await ReadErrorsAsync(response, cancellationToken);
        _logger.LogWarning("Maxio returned {StatusCode} for {Path}: {Errors}",
            (int)status, WithoutQuery(path), string.Join(" ", errors));

        if (status == HttpStatusCode.UnprocessableEntity)
        {
            if (errors.Any(e => e.StartsWith("Reference:", StringComparison.OrdinalIgnoreCase)
                && e.Contains("unique", StringComparison.OrdinalIgnoreCase)))
            {
                throw new DuplicateBillingReferenceException();
            }
            throw new BillingRejectedException(errors.Count > 0
                ? errors.ToArray()
                : new[] { "The billing service rejected the request." });
        }

        // Maxio asks callers to back off for minutes on 429, so it is surfaced rather than retried.
        if (status == HttpStatusCode.TooManyRequests)
        {
            throw new BillingUnavailableException(response.Headers.RetryAfter?.Delta ?? DefaultRetryAfter);
        }

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogWarning("Maxio refused the credentials. Check Maxio:ApiKey and Maxio:Subdomain / Maxio:BaseUrl.");
        }
        throw new BillingUnavailableException();
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new JsonException("Empty response.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or HttpRequestException)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response.");
            throw new BillingUnavailableException(innerException: ex);
        }
    }

    /// <summary>Maxio reports errors as {"errors": [..]} or {"errors": {"field": ..}}.</summary>
    private static async Task<List<string>> ReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var messages = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                Collect(errors, null, messages);
            }
        }
        catch (JsonException)
        {
            // Not every error response has a JSON body.
        }
        return messages;
    }

    private static void Collect(JsonElement element, string? field, List<string> messages)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                messages.Add(field is null ? element.GetString()! : $"{field}: {element.GetString()}");
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) Collect(item, field, messages);
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject()) Collect(property.Value, property.Name, messages);
                break;
        }
    }

    private static string WithoutQuery(string path) => path.Split('?')[0];
}
