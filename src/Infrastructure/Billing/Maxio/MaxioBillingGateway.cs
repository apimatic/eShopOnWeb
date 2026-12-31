using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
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
    private const int PageSize = 200;
    private const string DuplicateReferenceError = "Reference: must be unique";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient client, IOptions<MaxioOptions> options,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var products = await SendAsync<List<ProductEnvelope>>(HttpMethod.Get,
                               $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}",
                               body: null, cancellationToken)
                           ?? throw new BillingConfigurationException(
                               $"Product family '{_options.ProductFamilyHandle}' was not found in the billing system.");

            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p is { ArchivedAt: null, Handle.Length: > 0 })
                .Select(p => new SubscriptionPlan
                {
                    Handle = p!.Handle!,
                    Name = p.Name ?? p.Handle!,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit ?? string.Empty,
                    RequiresPaymentMethod = p.RequireCreditCard ?? false
                }));

            if (products.Count < PageSize)
            {
                return plans;
            }
        }
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var found = await SendAsync<CustomerEnvelope>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return found?.Customer is { } customer
            ? new BillingCustomer(customer.Id, customer.Reference ?? reference)
            : null;
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var body = new CreateCustomerBody(new NewCustomer(subscriber.FirstName, subscriber.LastName,
            subscriber.Email, subscriber.Reference));

        var created = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", body,
            cancellationToken, subscriber.Reference);

        return created?.Customer is { } customer
            ? new BillingCustomer(customer.Id, subscriber.Reference)
            : throw UnreadableWrite();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var found = await SendAsync<List<SubscriptionEnvelope>>(HttpMethod.Get,
                        $"customers/{customerId}/subscriptions.json", body: null, cancellationToken)
                    ?? throw new BillingUnavailableException("The billing customer could not be read.");

        return found
            .Where(s => s.Subscription is not null)
            .Select(s => Map(s.Subscription!))
            .ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var found = await SendAsync<SubscriptionEnvelope>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return found?.Subscription is { } subscription ? Map(subscription) : null;
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var body = new CreateSubscriptionBody(new NewSubscription(planHandle, customerId, reference,
            _options.PaymentCollectionMethod));

        var created = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body,
            cancellationToken, reference);

        return created?.Subscription is { } subscription ? Map(subscription) : throw UnreadableWrite();
    }

    private static CustomerSubscription Map(SubscriptionPayload s) => new()
    {
        Id = s.Id,
        CustomerId = s.Customer?.Id ?? 0,
        Reference = s.Reference,
        State = s.State ?? string.Empty,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        Currency = s.Currency,
        Interval = s.Product?.Interval ?? 0,
        IntervalUnit = s.Product?.IntervalUnit ?? string.Empty,
        BalanceInCents = s.BalanceInCents ?? 0,
        PaymentCollectionMethod = s.PaymentCollectionMethod,
        CancelAtEndOfPeriod = s.CancelAtEndOfPeriod ?? false,
        CreatedAt = s.CreatedAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        NextAssessmentAt = s.NextAssessmentAt
    };

    private void EnsureConfigured()
    {
        var missing = _options.MissingSettings();
        if (missing.Length > 0)
        {
            throw new BillingConfigurationException(
                $"Subscription billing is not configured. Missing: {string.Join(", ", missing)}.");
        }
    }

    /// <returns>The parsed body, or default when a GET finds nothing (404).</returns>
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken, string? reference = null)
    {
        var isWrite = method != HttpMethod.Get;
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        // Query strings carry user references, so only the path is ever logged.
        var logPath = path.Split('?')[0];
        try
        {
            using var response = await _client.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Path} returned {StatusCode}.",
                method, logPath, (int)response.StatusCode);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken);
            }

            if (response.StatusCode == HttpStatusCode.NotFound && !isWrite)
            {
                return default;
            }

            throw await ToExceptionAsync(response, isWrite, reference, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException ||
                                   ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} failed without a usable response.", method, logPath);
            throw new BillingUnavailableException("The billing system could not be reached. Please try again.",
                outcomeUnknown: isWrite, innerException: ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, bool isWrite,
        string? reference, CancellationToken cancellationToken)
    {
        var status = response.StatusCode;
        switch (status)
        {
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                _logger.LogError("Maxio refused the configured credentials ({StatusCode}).", (int)status);
                return new BillingUnavailableException("Subscription billing is temporarily unavailable.");

            case HttpStatusCode.UnprocessableEntity:
                var errors = await ReadErrorsAsync(response, cancellationToken);
                if (reference is not null &&
                    errors.Any(e => e.StartsWith(DuplicateReferenceError, StringComparison.OrdinalIgnoreCase)))
                {
                    return new BillingDuplicateReferenceException(reference);
                }

                _logger.LogWarning("Maxio rejected the request: {Errors}", string.Join(" ", errors));
                return new BillingRejectedException(errors);

            case HttpStatusCode.TooManyRequests:
                return new BillingUnavailableException("The billing system is busy. Please try again shortly.",
                    retryAfter: response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));

            default:
                _logger.LogError("Unexpected Maxio response status {StatusCode}.", (int)status);
                return new BillingUnavailableException("The billing system returned an error. Please try again.",
                    outcomeUnknown: isWrite && ((int)status >= 500 || status == HttpStatusCode.Conflict));
        }
    }

    // The "errors" member is a list, a single message, or an object keyed by field, depending on the endpoint.
    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var messages = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                Collect(errors, field: null, messages);
            }
        }
        catch (JsonException)
        {
            // Not JSON: the status code alone has to do.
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

    private static BillingUnavailableException UnreadableWrite() =>
        new("The billing system returned an unexpected response.", outcomeUnknown: true);
}
