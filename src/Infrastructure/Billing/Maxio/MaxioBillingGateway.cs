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
/// Maxio Advanced Billing over its REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PAGE_SIZE = 200;
    private const int READ_ATTEMPTS = 3;

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly MaxioRequestGate _gate;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient,
        IOptions<MaxioSettings> settings,
        MaxioRequestGate gate,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _gate = gate;
        _logger = logger;
    }

    /// <summary>Base delay between attempts to repeat a failed read.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var items = await GetAsync<List<MaxioProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PAGE_SIZE}", cancellationToken)
                ?? throw new BillingException(BillingErrorKind.NotConfigured,
                    "The configured subscription product family does not exist.");

            plans.AddRange(items
                .Select(i => i.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p!.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                    p.Interval, p.IntervalUnit ?? string.Empty, p.RequireCreditCard)));

            if (items.Count < PAGE_SIZE)
            {
                return plans;
            }
        }
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var envelope = await GetAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope?.Customer is { } customer ? new BillingCustomer(customer.Id, customer.Reference ?? reference) : null;
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new MaxioCreateCustomerRequest(
            new MaxioNewCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        var envelope = await PostAsync<MaxioCreateCustomerRequest, MaxioCustomerEnvelope>(
            "customers.json", request, cancellationToken);

        return envelope.Customer is { } created
            ? new BillingCustomer(created.Id, created.Reference ?? customer.Reference)
            : throw UnreadableResponse(outcomeUnknown: true);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var items = await GetAsync<List<MaxioSubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken)
            ?? throw UnreadableResponse(outcomeUnknown: false);

        // A site can host several catalogs; only report the one this application sells.
        return items
            .Select(i => i.Subscription)
            .Where(s => string.Equals(s?.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle,
                StringComparison.OrdinalIgnoreCase))
            .Select(s => Map(s!))
            .ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string uniquenessToken, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new MaxioCreateSubscriptionRequest(
            new MaxioNewSubscription(planHandle, customerId, await GetInvoiceCollectionMethodAsync(cancellationToken)),
            uniquenessToken);
        var envelope = await PostAsync<MaxioCreateSubscriptionRequest, MaxioSubscriptionEnvelope>(
            "subscriptions.json", request, cancellationToken);

        return envelope.Subscription is { } created ? Map(created) : throw UnreadableResponse(outcomeUnknown: true);
    }

    /// <summary>
    /// No card is collected, so subscribers are invoiced. The name of that collection method depends
    /// on the site's invoicing architecture.
    /// </summary>
    private async Task<string> GetInvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_gate.InvoiceCollectionMethod is null)
        {
            var site = (await GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken))?.Site
                ?? throw UnreadableResponse(outcomeUnknown: false);
            _gate.InvoiceCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        }

        return _gate.InvoiceCollectionMethod;
    }

    private static CustomerSubscription Map(MaxioSubscription s)
    {
        var subscription = new CustomerSubscription(
            s.Id,
            s.State ?? "unknown",
            s.Product?.Handle ?? string.Empty,
            s.Product?.Name ?? string.Empty,
            s.ProductPriceInCents,
            s.Currency,
            s.Product?.Interval ?? 0,
            s.Product?.IntervalUnit ?? string.Empty,
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            s.CurrentPeriodEndsAt,
            s.CreatedAt,
            s.CancelAtEndOfPeriod ?? false);

        return subscription.IsEnded ? subscription with { NextBillingAt = null } : subscription;
    }

    private void EnsureConfigured()
    {
        if (_settings.DescribeProblem() is { } problem)
        {
            _logger.LogError("Subscription billing is not configured: {Problem}.", problem);
            throw new BillingException(BillingErrorKind.NotConfigured, "Subscription billing is not configured.");
        }
    }

    /// <summary>Returns null on 404. Reads are safe to repeat after transient failures.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = CreateRequest(HttpMethod.Get, path);
                using var response = await SendAsync(request, isWrite: false, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                await EnsureSuccessAsync(response, isWrite: false, cancellationToken);
                return await ReadAsync<T>(response, isWrite: false, cancellationToken);
            }
            // Throttled requests (RetryAfter set) are not repeated: Maxio asks clients to back off.
            catch (BillingException ex) when (ex.Kind == BillingErrorKind.Unavailable && ex.RetryAfter is null
                && attempt < READ_ATTEMPTS)
            {
                await Task.Delay(RetryDelay * attempt, cancellationToken);
            }
        }
    }

    /// <summary>Writes are never repeated here; callers reconcile by reading.</summary>
    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body,
        CancellationToken cancellationToken) where TResponse : class
    {
        using var request = CreateRequest(HttpMethod.Post, path);
        request.Content = JsonContent.Create(body, options: _json);
        using var response = await SendAsync(request, isWrite: true, cancellationToken);
        await EnsureSuccessAsync(response, isWrite: true, cancellationToken);
        return await ReadAsync<TResponse>(response, isWrite: true, cancellationToken);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        _settings.TryGetBaseAddress(out var baseAddress);
        var request = new HttpRequestMessage(method, new Uri(baseAddress!, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, bool isWrite,
        CancellationToken cancellationToken)
    {
        // The query string can hold the shopper's email address, so only the path is logged.
        var path = request.RequestUri!.AbsolutePath;
        try
        {
            var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Path} responded {StatusCode}.",
                request.Method, path, (int)response.StatusCode);
            return response;
        }
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} failed.", request.Method, path);
            throw new BillingException(BillingErrorKind.Unavailable, "The billing service could not be reached.", ex)
            {
                OutcomeUnknown = isWrite
            };
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, bool isWrite, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        var path = response.RequestMessage?.RequestUri?.AbsolutePath;
        _logger.LogWarning("Maxio {Path} failed with {StatusCode}: {Errors}", path, (int)response.StatusCode,
            string.Join("; ", errors));

        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                throw new BillingException(BillingErrorKind.NotConfigured, "Subscription billing is not configured correctly.");
            case HttpStatusCode.Conflict:
                throw new BillingException(BillingErrorKind.DuplicateSubmission, "The request was already submitted.");
            case HttpStatusCode.UnprocessableEntity:
                throw new BillingException(BillingErrorKind.Rejected, "The billing service rejected the request.")
                {
                    Errors = errors
                };
            case HttpStatusCode.TooManyRequests:
                throw new BillingException(BillingErrorKind.Unavailable, "The billing service is busy. Try again later.")
                {
                    RetryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(2)
                };
            default:
                throw new BillingException(BillingErrorKind.Unavailable, "The billing service failed.")
                {
                    OutcomeUnknown = isWrite && (int)response.StatusCode >= 500
                };
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, bool isWrite, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken)
                ?? throw UnreadableResponse(isWrite);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Unreadable response from Maxio.");
            throw UnreadableResponse(isWrite);
        }
    }

    private static BillingException UnreadableResponse(bool outcomeUnknown) =>
        new(BillingErrorKind.Unavailable, "The billing service returned an unexpected response.")
        {
            OutcomeUnknown = outcomeUnknown
        };

    /// <summary>Maxio reports errors either as a list of messages or as an object of field messages.</summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        var messages = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    messages.AddRange(errors.EnumerateArray().Select(e => e.ToString()));
                }
                else if (errors.ValueKind == JsonValueKind.Object)
                {
                    messages.AddRange(errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}"));
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (e.g. a proxy error page): there is nothing useful to report.
        }

        return messages;
    }
}
