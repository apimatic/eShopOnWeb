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
/// <see cref="IBillingGateway"/> over the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    // No card is captured, so signups are invoiced. With "automatic" (the usual site default) Maxio
    // refuses a paid signup that has no payment method on file.
    private const string CollectionMethod = "remittance";

    private const int PageSize = 200;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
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

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var batch = await SendAsync<List<ProductEnvelope>>(HttpMethod.Get,
                    $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}",
                    body: null, cancellationToken)
                ?? throw new BillingConfigurationException(
                    $"Maxio has no product family with the handle configured in {MaxioOptions.SectionName}:ProductFamilyHandle.");

            plans.AddRange(batch
                .Select(e => e.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p!.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                    p.Interval, p.IntervalUnit ?? string.Empty, p.RequireCreditCard, p.InitialChargeInCents,
                    p.TrialInterval, p.TrialInterval is null ? null : p.TrialIntervalUnit)));

            if (batch.Count < PageSize) return plans;
        }
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var found = await SendAsync<CustomerEnvelope>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);
        return found?.Customer is { } c ? new BillingCustomer(c.Id, c.Reference ?? reference) : null;
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var body = new CreateCustomerEnvelope(new CreateCustomer(
            subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference));
        var created = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", body, cancellationToken);
        return created?.Customer is { } c
            ? new BillingCustomer(c.Id, c.Reference ?? subscriber.Reference)
            : throw UnexpectedResponse();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListCustomerSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var items = await SendAsync<List<SubscriptionEnvelope>>(HttpMethod.Get,
                $"customers/{customerId}/subscriptions.json", body: null, cancellationToken)
            ?? throw UnexpectedResponse();
        return items.Where(e => e.Subscription is not null).Select(e => Map(e.Subscription!)).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var found = await SendAsync<SubscriptionEnvelope>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);
        return found?.Subscription is { } s ? Map(s) : null;
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var body = new CreateSubscriptionEnvelope(new CreateSubscription(
            subscription.PlanHandle, subscription.CustomerId, CollectionMethod, subscription.Reference));
        var created = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body,
            cancellationToken);
        return created?.Subscription is { } s ? Map(s) : throw UnexpectedResponse();
    }

    private static CustomerSubscription Map(Subscription s) => new()
    {
        Id = s.Id,
        CustomerId = s.Customer?.Id ?? 0,
        Reference = s.Reference,
        State = s.State ?? string.Empty,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        Currency = s.Currency,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit,
        // Maxio keeps the old date on ended subscriptions, but nothing more will be billed.
        NextBillingAt = SubscriptionStates.IsEnded(s.State ?? string.Empty) ? null : s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CreatedAt = s.CreatedAt,
        PaymentCollectionMethod = s.PaymentCollectionMethod,
        CancelAtEndOfPeriod = s.CancelAtEndOfPeriod ?? false
    };

    private void EnsureConfigured()
    {
        if (!_options.IsConfigured)
        {
            throw new BillingConfigurationException(
                $"Set {MaxioOptions.SectionName}:ApiKey, {MaxioOptions.SectionName}:ProductFamilyHandle and either " +
                $"{MaxioOptions.SectionName}:Subdomain or a valid {MaxioOptions.SectionName}:BaseUrl.");
        }
    }

    /// <summary>Returns null on 404. Every other failure becomes a <see cref="BillingException"/>.</summary>
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // HTTP Basic with the API key as user name and "x" as password.
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x")));
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);

        // Paths carry user references in the query string, so only the part before it is logged.
        var operation = $"{method} {path.Split('?')[0]}";
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                    ?? throw UnexpectedResponse();
            }

            if (response.StatusCode == HttpStatusCode.NotFound && method == HttpMethod.Get) return null;

            _logger.LogWarning("Maxio {Operation} returned {StatusCode}.", operation, (int)response.StatusCode);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                case HttpStatusCode.Forbidden:
                    throw new BillingConfigurationException(
                        $"Maxio refused the credentials ({(int)response.StatusCode}). Check {MaxioOptions.SectionName}:ApiKey.");
                case HttpStatusCode.BadRequest:
                case HttpStatusCode.Conflict:
                case HttpStatusCode.UnprocessableEntity:
                    throw new BillingRequestRejectedException(await ReadErrorsAsync(response, cancellationToken));
                default:
                    throw new BillingUnavailableException(
                        $"Maxio {operation} failed with status {(int)response.StatusCode}.");
            }
        }
        catch (HttpRequestException ex)
        {
            throw new BillingUnavailableException($"Maxio {operation} could not be completed.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException($"Maxio {operation} timed out.", ex);
        }
        catch (JsonException ex)
        {
            throw new BillingUnavailableException($"Maxio {operation} returned an unreadable response.", ex);
        }
    }

    /// <summary>
    /// Maxio reports errors as {"errors": [..]}, or for some resources as {"errors": {..}} or a string.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var element))
            {
                Collect(element, errors);
            }
        }
        catch (JsonException)
        {
            // Not JSON; the status code alone has to do.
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

    private static BillingUnavailableException UnexpectedResponse() =>
        new("Maxio returned an unexpected response.");
}
