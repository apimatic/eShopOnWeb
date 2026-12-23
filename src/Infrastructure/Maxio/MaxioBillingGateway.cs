using System;
using System.Collections.Generic;
using System.Diagnostics;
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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Billing API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // the API maximum
    private static readonly TimeSpan RateLimitBackOff = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient client, IOptions<MaxioOptions> options, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var products = await SendAsync<List<ProductEnvelope>>(HttpMethod.Get,
                    $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}",
                    body: null, notFoundIsNull: true, cancellationToken)
                ?? throw new BillingNotConfiguredException(
                    $"The product family set in {MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)} was not found.");

            plans.AddRange(products
                .Select(envelope => envelope.Product)
                // Plans are addressed by handle, so a product without one cannot be offered.
                .Where(product => product is { ArchivedAt: null } && !string.IsNullOrEmpty(product.Handle))
                .Select(product => new SubscriptionPlan(
                    product!.Handle!,
                    product.Name ?? product.Handle!,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit ?? "month",
                    product.TrialInterval,
                    product.TrialIntervalUnit,
                    product.InitialChargeInCents,
                    product.RequireCreditCard)));

            if (products.Count < PageSize) return plans;
        }
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            body: null, notFoundIsNull: true, cancellationToken);

        return envelope?.Customer is { } customer ? new BillingCustomer(customer.Id, customer.Reference) : null;
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var body = new CreateCustomerEnvelope(
            new CreateCustomer(subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference),
            NewUniquenessToken());

        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", body,
            notFoundIsNull: false, cancellationToken);

        var customer = envelope?.Customer ?? throw UnreadableResponse();
        return new BillingCustomer(customer.Id, customer.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var envelopes = await SendAsync<List<SubscriptionEnvelope>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", body: null, notFoundIsNull: false, cancellationToken);

        return (envelopes ?? throw UnreadableResponse())
            .Where(envelope => envelope.Subscription is not null)
            .Select(envelope => ToSubscription(envelope.Subscription!))
            .ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        var body = new CreateSubscriptionEnvelope(
            new CreateSubscription(planHandle, customerId, reference, _options.PaymentCollectionMethod),
            NewUniquenessToken());

        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body,
            notFoundIsNull: false, cancellationToken);

        return ToSubscription(envelope?.Subscription ?? throw UnreadableResponse());
    }

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription) => new(
        subscription.Id,
        subscription.State ?? "unknown",
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents,
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit,
        subscription.NextAssessmentAt,
        subscription.CurrentPeriodEndsAt,
        subscription.CancelAtEndOfPeriod ?? false,
        subscription.CreatedAt);

    // A token is used once: Maxio remembers it for an hour even when it rejects the request,
    // so it guards against the same request being delivered twice, not against a user retrying.
    private static string NewUniquenessToken() => Guid.NewGuid().ToString("N");

    private static BillingUnavailableException UnreadableResponse() =>
        new("The billing system returned a response that could not be read.");

    private void EnsureConfigured()
    {
        if (_options.TryGetMissingSettings(out var missing))
        {
            _logger.LogError("Subscription billing is not configured. Missing: {MissingSettings}", missing);
            throw new BillingNotConfiguredException("Subscription billing is not configured.");
        }
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool notFoundIsNull,
        CancellationToken cancellationToken) where T : class
    {
        EnsureConfigured();

        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        }

        // Query strings can carry a shopper's email address, so only the path is logged.
        var loggedPath = path.Split('?')[0];
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var response = await _client.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Path} responded {StatusCode} in {Elapsed} ms",
                method, loggedPath, (int)response.StatusCode, stopwatch.ElapsedMilliseconds);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
            }

            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound when notFoundIsNull:
                    return null;
                case HttpStatusCode.UnprocessableEntity:
                    var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                    _logger.LogWarning("Maxio rejected {Method} {Path}: {Errors}", method, loggedPath, string.Join(" ", errors));
                    throw new BillingRejectedException(errors);
                case HttpStatusCode.TooManyRequests:
                    throw new BillingUnavailableException("The billing system is rate limiting requests.",
                        response.Headers.RetryAfter?.Delta ?? RateLimitBackOff);
                case HttpStatusCode.Unauthorized:
                case HttpStatusCode.Forbidden:
                    _logger.LogError("Maxio refused the configured credentials ({StatusCode})", (int)response.StatusCode);
                    throw new BillingUnavailableException("The billing system refused the configured credentials.");
                default:
                    throw new BillingUnavailableException(
                        $"The billing system responded with status {(int)response.StatusCode}.");
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} failed", method, loggedPath);
            throw new BillingUnavailableException("The billing system could not be reached.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} {Path} timed out", method, loggedPath);
            throw new BillingUnavailableException("The billing system did not respond in time.", innerException: ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Path} returned unreadable JSON", method, loggedPath);
            throw UnreadableResponse();
        }
    }

    // Maxio reports errors as {"errors": ["..."]} or {"errors": {"field": "..."}}.
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                return errors.ValueKind switch
                {
                    JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                    JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                    _ => new List<string> { errors.ToString() }
                };
            }
        }
        catch (JsonException)
        {
            // Fall through: the status code alone says it was rejected.
        }

        return Array.Empty<string>();
    }
}
