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

/// <summary>Maxio Advanced Billing implementation of the billing gateway.</summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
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
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!.Trim());
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}";
            var products = await SendAsync<List<ProductEnvelope>>(HttpMethod.Get, path, null, cancellationToken)
                ?? throw new BillingConfigurationException("The configured product family does not exist in the billing system.");

            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p!.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                    p.Interval, p.IntervalUnit ?? "month", p.RequireCreditCard)));

            if (products.Count < PageSize) break;
        }

        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}";
        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Get, path, null, cancellationToken);
        return envelope?.Customer?.Id;
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = new CreateCustomerEnvelope(new CreateCustomerContract(
            subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.CustomerReference));

        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", body, cancellationToken,
            subscriber.CustomerReference);
        return envelope?.Customer?.Id ?? throw UnexpectedResponse();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var envelopes = await SendAsync<List<SubscriptionEnvelope>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", null, cancellationToken)
            ?? throw UnexpectedResponse();

        return envelopes.Where(e => e.Subscription is not null).Select(e => Map(e.Subscription!)).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string subscriptionReference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var collectionMethod = string.IsNullOrWhiteSpace(_options.PaymentCollectionMethod)
            ? null
            : _options.PaymentCollectionMethod.Trim();
        var body = new CreateSubscriptionEnvelope(new CreateSubscriptionContract(
            planHandle, customerId, subscriptionReference, collectionMethod));

        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body,
            cancellationToken, subscriptionReference);
        return envelope?.Subscription is { } subscription ? Map(subscription) : throw UnexpectedResponse();
    }

    private static CustomerSubscription Map(SubscriptionContract s) => new(
        s.Id,
        s.Reference,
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
        s.CancelAtEndOfPeriod ?? false,
        s.PaymentCollectionMethod);

    private void EnsureConfigured()
    {
        if (_options.DescribeMissingSettings() is { } problem)
        {
            _logger.LogError("Maxio billing is not configured: {Problem}", problem);
            throw new BillingConfigurationException("Subscription billing is not configured.");
        }
    }

    /// <summary>
    /// Sends a request and reads the JSON response. A GET that answers 404 returns null; every other
    /// failure is translated into a <see cref="BillingException"/>.
    /// </summary>
    /// <param name="uniqueReference">For writes, the unique reference being claimed.</param>
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken, string? uniqueReference = null) where T : class
    {
        // Query strings carry customer references, so only the path goes to the log.
        var logPath = path.Split('?')[0];

        using var request = new HttpRequestMessage(method, new Uri(_options.GetBaseAddress(), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey!.Trim()}:X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw UnexpectedResponse();
            }

            if (response.StatusCode == HttpStatusCode.NotFound && method == HttpMethod.Get)
            {
                return null;
            }

            var errors = await ReadErrorsAsync(response, cancellationToken);
            _logger.LogWarning("Maxio {Method} {Path} returned {Status}: {Errors}",
                method, logPath, (int)response.StatusCode, string.Join(" | ", errors));
            throw Translate(method, response, errors, uniqueReference);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} could not be sent.", method, logPath);
            throw new BillingUnavailableException("The billing system could not be reached.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} {Path} timed out.", method, logPath);
            throw new BillingUnavailableException("The billing system did not respond in time.", innerException: ex);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} returned an unreadable response.", method, logPath);
            throw new BillingUnavailableException("The billing system returned an unreadable response.", innerException: ex);
        }
    }

    private static BillingException Translate(HttpMethod method, HttpResponseMessage response,
        IReadOnlyList<string> errors, string? uniqueReference)
    {
        var status = response.StatusCode;

        if (status == HttpStatusCode.TooManyRequests)
        {
            return new BillingUnavailableException("The billing system is busy. Please try again shortly.",
                response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
        }

        if (status >= HttpStatusCode.InternalServerError || status == HttpStatusCode.RequestTimeout)
        {
            return new BillingUnavailableException("The billing system is temporarily unavailable.");
        }

        // A 422 on a read is an account or site block rather than anything the caller can correct.
        if (status == HttpStatusCode.UnprocessableEntity && method != HttpMethod.Get)
        {
            var referenceTaken = uniqueReference is not null && errors.Any(e =>
                e.Contains("reference", StringComparison.OrdinalIgnoreCase) &&
                (e.Contains("taken", StringComparison.OrdinalIgnoreCase) || e.Contains("unique", StringComparison.OrdinalIgnoreCase)));

            return referenceTaken
                ? new BillingReferenceTakenException(uniqueReference!)
                : new BillingRejectedException(errors);
        }

        return new BillingProviderException("The billing system refused the request.");
    }

    /// <summary>Maxio reports errors as a list, as a field-to-message object, or as a single string.</summary>
    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                (document.RootElement.TryGetProperty("errors", out var element) ||
                 document.RootElement.TryGetProperty("error", out element)))
            {
                Collect(element, null, errors);
            }
        }
        catch (JsonException)
        {
            // Not JSON (for example an HTML error page); the status code is all we have.
        }
        return errors;

        static void Collect(JsonElement element, string? field, List<string> into)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    into.Add(field is null ? element.GetString()! : $"{field}: {element.GetString()}");
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Collect(item, field, into);
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject()) Collect(property.Value, property.Name, into);
                    break;
            }
        }
    }

    private static BillingUnavailableException UnexpectedResponse() =>
        new("The billing system returned an unexpected response.");
}
