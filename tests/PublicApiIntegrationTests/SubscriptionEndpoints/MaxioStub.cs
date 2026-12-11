using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>One request the stub received (body buffered inside the handler, before the SDK disposes it).</summary>
public sealed record StubbedRequest(HttpMethod Method, string PathAndQuery, string? Body);

/// <summary>
/// Fake Maxio: an HttpMessageHandler plugged in as the primary handler of the SDK's named HttpClient,
/// so the real SDK, gateway and service run end to end with no network traffic.
/// </summary>
public sealed class MaxioStubHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<StubbedRequest> _requests = new();

    public Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> Responder { get; set; } =
        (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

    public IReadOnlyList<StubbedRequest> Requests => _requests.ToList();

    public int Count(HttpMethod method, string pathPrefix) =>
        _requests.Count(r => r.Method == method && r.PathAndQuery.StartsWith(pathPrefix, StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        _requests.Enqueue(new StubbedRequest(request.Method, request.RequestUri!.PathAndQuery, body));
        var response = await Responder(request, body);
        response.RequestMessage = request;
        return response;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };
}

/// <summary>Builds a PublicApi host whose Maxio traffic goes to a <see cref="MaxioStubHandler"/>.</summary>
public static class MaxioTestHost
{
    public static WebApplicationFactory<Program> Create(MaxioStubHandler stub)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => stub);
            });
        });

        // The in-memory database is shared by every host in the test process: start from empty claim tables.
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.SubscriptionEnrollments.RemoveRange(db.SubscriptionEnrollments.ToList());
        db.BillingCustomerLinks.RemoveRange(db.BillingCustomerLinks.ToList());
        db.SaveChanges();

        return factory;
    }

    public static HttpClient AuthenticatedClient(this WebApplicationFactory<Program> factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}

/// <summary>Canned Maxio payloads (wire names as declared by the SDK models).</summary>
public static class MaxioPayloads
{
    public const int CustomerId = 501;
    public const int SubscriptionId = 9001;

    public const string Products = """
        [
          { "product": { "id": 11, "name": "Basic Plan", "handle": "basic-plan", "description": "Basic", "price_in_cents": 2900, "interval": 1, "interval_unit": "month", "require_credit_card": false, "product_family": { "handle": "test-family" } } },
          { "product": { "id": 12, "name": "Pro Plan", "handle": "eshop-pro", "description": "Pro", "price_in_cents": 29900, "interval": 1, "interval_unit": "month", "require_credit_card": false, "product_family": { "handle": "test-family" } } },
          { "product": { "id": 13, "name": "Card Plan", "handle": "needs-card", "price_in_cents": 1000, "interval": 1, "interval_unit": "month", "require_credit_card": true } },
          { "product": { "id": 14, "name": "Old Plan", "handle": "old-plan", "price_in_cents": 500, "interval": 1, "interval_unit": "month", "archived_at": "2024-01-01T00:00:00-05:00" } }
        ]
        """;

    public static string Customer(string reference) =>
        $$"""{ "customer": { "id": {{CustomerId}}, "reference": "{{reference}}", "email": "{{reference}}", "first_name": "Demouser", "last_name": "Customer" } }""";

    public static string Subscription(string reference, string handle = "eshop-pro", long price = 29900, string state = "active", int id = SubscriptionId) =>
        $$"""{ "subscription": {{SubscriptionObject(reference, handle, price, state, id)}} }""";

    public static string SubscriptionObject(string reference, string handle = "eshop-pro", long price = 29900, string state = "active", int id = SubscriptionId) =>
        $$"""
        { "id": {{id}}, "state": "{{state}}", "reference": "{{reference}}", "product_price_in_cents": {{price}}, "currency": "USD",
          "current_period_started_at": "2026-12-12T10:00:00-05:00", "current_period_ends_at": "2027-01-12T10:00:00-05:00",
          "next_assessment_at": "2027-01-12T10:00:00-05:00", "created_at": "2026-12-12T10:00:00-05:00",
          "customer": { "id": {{CustomerId}} },
          "product": { "id": 12, "name": "Pro Plan", "handle": "{{handle}}", "price_in_cents": {{price}}, "interval": 1, "interval_unit": "month" } }
        """;

    /// <summary>Extracts subscription[reference] from a CreateSubscription request body.</summary>
    public static string ReferenceFrom(string? createSubscriptionBody)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(createSubscriptionBody!);
        return doc.RootElement.GetProperty("subscription").GetProperty("reference").GetString()!;
    }
}
