using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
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

public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;

    // No card is captured, so renewals are invoiced. Automatic collection is refused without a payment method.
    private const string CollectionMethod = "remittance";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var products = await GetAsync<List<ProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw UnexpectedResponse();

            plans.AddRange(products
                .Select(e => e.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p!.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                    p.Interval, p.IntervalUnit ?? string.Empty, p.RequireCreditCard)));

            if (products.Count < PageSize) return plans;
        }
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, notFoundIsNull: true);
        return envelope is null ? null : ToCustomer(envelope);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        var body = new CreateCustomerBody(new CreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        return ToCustomer(await PostAsync<CustomerEnvelope>("customers.json", body, cancellationToken));
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var envelopes = await GetAsync<List<SubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken)
            ?? throw UnexpectedResponse();
        return envelopes.Select(ToSubscription).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await GetAsync<SubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, notFoundIsNull: true);
        return envelope is null ? null : ToSubscription(envelope);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken)
    {
        var body = new CreateSubscriptionBody(new CreateSubscription(
            subscription.PlanHandle, subscription.CustomerId, subscription.Reference, CollectionMethod));
        return ToSubscription(await PostAsync<SubscriptionEnvelope>("subscriptions.json", body, cancellationToken));
    }

    private static BillingCustomer ToCustomer(CustomerEnvelope envelope) => envelope.Customer is { Id: > 0 } c
        ? new BillingCustomer(c.Id, c.Reference ?? string.Empty)
        : throw UnexpectedResponse();

    private static CustomerSubscription ToSubscription(SubscriptionEnvelope envelope) =>
        envelope.Subscription is { Id: > 0, State: not null } s
            ? new CustomerSubscription(s.Id, s.Customer?.Id ?? 0, s.Reference, s.Product?.Handle, s.Product?.Name,
                s.ProductPriceInCents, s.Currency, s.Product?.Interval ?? 0, s.Product?.IntervalUnit, s.State,
                s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CreatedAt, s.CancelAtEndOfPeriod ?? false, s.PaymentCollectionMethod)
            : throw UnexpectedResponse();

    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken, bool notFoundIsNull = false) where T : class
    {
        EnsureConfigured();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync<T>(request, notFoundIsNull, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        EnsureConfigured();
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, body.GetType(), options: JsonOptions)
        };
        return await SendAsync<T>(request, notFoundIsNull: false, cancellationToken) ?? throw UnexpectedResponse();
    }

    private async Task<T?> SendAsync<T>(HttpRequestMessage request, bool notFoundIsNull, CancellationToken cancellationToken) where T : class
    {
        // Query strings carry user references, so only the path is logged.
        var operation = $"{request.Method} {request.RequestUri?.OriginalString.Split('?')[0]}";
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken) ?? throw UnexpectedResponse();
            }

            if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound) return null;

            throw await ToExceptionAsync(operation, response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "Maxio request {Operation} failed.", operation);
            throw new BillingException(BillingError.Unavailable, "The billing service could not be reached.", innerException: ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(string operation, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        var status = (int)response.StatusCode;
        _logger.LogWarning("Maxio request {Operation} returned {StatusCode}: {Errors}", operation, status, string.Join("; ", errors));

        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new BillingException(BillingError.NotConfigured, "The billing service rejected the configured credentials."),
            HttpStatusCode.NotFound =>
                new BillingException(BillingError.NotConfigured, "The configured billing site or product family was not found."),
            HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity =>
                new BillingException(BillingError.Rejected, "The billing service rejected the request.", errors),
            _ => new BillingException(BillingError.Unavailable, $"The billing service failed with status {status}.")
        };
    }

    // Errors arrive as {"errors":["..."]}, {"errors":{"field":["..."]}} or {"error":"..."}.
    private static IReadOnlyList<string> ReadErrors(string content)
    {
        var errors = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.Name is "errors" or "error") Collect(property.Value, errors);
                }
            }
        }
        catch (JsonException)
        {
            // A non-JSON error page has nothing useful for the caller.
        }
        return errors;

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

    private void EnsureConfigured()
    {
        if (!_settings.IsConfigured)
        {
            throw new BillingException(BillingError.NotConfigured,
                "Set Maxio:ApiKey, Maxio:ProductFamilyHandle and Maxio:Subdomain (or Maxio:BaseUrl).");
        }
    }

    private static BillingException UnexpectedResponse() =>
        new(BillingError.Unavailable, "The billing service returned an unexpected response.");
}
