using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Advanced Billing HTTP API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http,
        IOptions<MaxioSettings> settings,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var family = _settings.GetProductFamilyHandle();
        var currency = (await GetSiteAsync(cancellationToken)).Currency ?? string.Empty;

        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var batch = await SendAsync<List<ProductEnvelope>>(HttpMethod.Get,
                    $"product_families/handle:{Uri.EscapeDataString(family)}/products.json?page={page}&per_page={PageSize}",
                    body: null, cancellationToken)
                ?? throw new BillingConfigurationException(
                    $"The product family '{family}' (Maxio:ProductFamilyHandle) does not exist on this Maxio site.");

            products.AddRange(batch.Select(e => e.Product).OfType<MaxioProduct>());
            if (batch.Count < PageSize) break;
        }

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                p.PriceInCents ?? 0,
                currency,
                p.Interval ?? 0,
                p.IntervalUnit ?? string.Empty,
                p.RequireCreditCard ?? false))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<CustomerEnvelope>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return response?.Customer?.Id;
    }

    public async Task<long> CreateCustomerAsync(string reference, Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        // Maxio requires a first and last name; eShopOnWeb only knows the shopper's e-mail address.
        var firstName = subscriber.Email.Split('@')[0];
        var body = new CreateCustomerEnvelope(new CreateCustomerBody(
            string.IsNullOrWhiteSpace(firstName) ? subscriber.UserName : firstName,
            "(eShopOnWeb)",
            subscriber.Email,
            reference));

        var response = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", body, cancellationToken);

        return response?.Customer?.Id ?? throw UnexpectedResponse("customers.json");
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var response = await SendAsync<List<SubscriptionEnvelope>>(HttpMethod.Get, path, body: null, cancellationToken)
            ?? throw UnexpectedResponse(path);

        return response.Select(e => e.Subscription).OfType<MaxioSubscription>().Select(Map).ToList();
    }

    public async Task<BillingSubscription?> FindSubscriptionAsync(string reference,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync<SubscriptionEnvelope>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return response?.Subscription is { } subscription ? Map(subscription) : null;
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken)
    {
        // There is no card capture, so the subscription is billed by invoice. With "automatic"
        // collection (the site default) Maxio refuses a paid signup that has no payment method.
        // Sites on the older Statements architecture call invoice billing "invoice".
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

        var body = new CreateSubscriptionEnvelope(
            new CreateSubscriptionBody(planHandle, customerId, collectionMethod, reference));

        var response = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body,
            cancellationToken);

        return response?.Subscription is { } subscription
            ? Map(subscription)
            : throw UnexpectedResponse("subscriptions.json");
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-site:{_settings.GetBaseAddress()}";
        if (_cache.TryGetValue(cacheKey, out MaxioSite? cached) && cached is not null) return cached;

        var site = (await SendAsync<SiteEnvelope>(HttpMethod.Get, "site.json", body: null, cancellationToken))?.Site
            ?? throw UnexpectedResponse("site.json");

        return _cache.Set(cacheKey, site, SiteCacheDuration);
    }

    private static BillingSubscription Map(MaxioSubscription s) => new(
        s.Id,
        s.Customer?.Id ?? 0,
        s.State ?? "unknown",
        s.Product?.Handle,
        s.Product?.Name,
        // The price the subscription was signed up at, which can lag behind the catalog price.
        s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        s.Currency ?? string.Empty,
        s.Product?.Interval ?? 0,
        s.Product?.IntervalUnit ?? string.Empty,
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CreatedAt,
        s.CancelAtEndOfPeriod ?? false,
        s.Reference);

    /// <returns>The response body, or null when a GET finds nothing (404).</returns>
    private async Task<T?> SendAsync<T>(HttpMethod method, string relativePath, object? body,
        CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(method, new Uri(_settings.GetBaseAddress(), relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.GetApiKey()}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        // Queries carry customer references (e-mail addresses), so only the path is logged.
        var loggedPath = relativePath.Split('?')[0];
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Path} responded {StatusCode} in {Elapsed} ms",
                method, loggedPath, (int)response.StatusCode, timer.ElapsedMilliseconds);

            if (response.StatusCode == HttpStatusCode.NotFound && method == HttpMethod.Get) return null;
            if (!response.IsSuccessStatusCode) throw await ToExceptionAsync(response, loggedPath, cancellationToken);

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken)
                ?? throw UnexpectedResponse(loggedPath);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} failed after {Elapsed} ms",
                method, loggedPath, timer.ElapsedMilliseconds);
            throw new BillingUnavailableException($"Maxio {method} {loggedPath} failed.", ex);
        }
    }

    private static async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, string path,
        CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                return new BillingConfigurationException(
                    $"Maxio refused the credentials (HTTP {status}). Check Maxio:ApiKey and the site address.");
            case HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity:
                return new BillingRejectedException(
                    ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken)));
            default:
                return new BillingUnavailableException($"Maxio responded with HTTP {status} to {path}.");
        }
    }

    /// <summary>
    /// Maxio reports errors as {"errors": [..]}, and for some resources as {"errors": {field: ..}}.
    /// </summary>
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                _ => new List<string> { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static BillingUnavailableException UnexpectedResponse(string path) =>
        new($"Maxio returned an unexpected response from {path}.");
}
