using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTest
{
    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConcurrentEnrollmentCreatesOnceAndRecoversLostResponses(bool loseWriteResponses)
    {
        using var maxio = new MaxioHandler(loseWriteResponses);
        var databaseName = Guid.NewGuid().ToString();
        using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = "test-api-key",
                    ["Maxio:Subdomain"] = "unused",
                    ["Maxio:BaseUrl"] = "https://maxio.invalid/billing",
                    ["Maxio:ProductFamilyHandle"] = "test-family"
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(databaseName));
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(databaseName));
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio);
            });
        });

        using var shopper = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var unauthorized = await shopper.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        await SignInAsync(shopper, "demouser@microsoft.com");

        var plans = await shopper.GetFromJsonAsync<SubscriptionPlan[]>("api/subscription-plans");
        Assert.AreEqual("test-plan", plans![0].Handle);
        Assert.AreEqual(2900, plans[0].PriceInCents);
        var invalid = await shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("outside-family"));
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.AreEqual(0, maxio.CustomerCreates);

        var responses = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("test-plan")),
            shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("test-plan")));
        foreach (var response in responses)
        {
            response.EnsureSuccessStatusCode();
            var subscribed = await response.Content.ReadFromJsonAsync<SubscriptionSummary>();
            Assert.AreEqual(7, subscribed!.Id);
            Assert.AreEqual("active", subscribed.State);
            Assert.IsNotNull(subscribed.NextBillingDate);
        }
        Assert.AreEqual(1, maxio.CustomerCreates);
        Assert.AreEqual(1, maxio.SubscriptionCreates);

        var mine = await shopper.GetFromJsonAsync<SubscriptionSummary[]>("api/my-subscriptions");
        Assert.AreEqual(1, mine!.Length);
        Assert.AreEqual(7, mine[0].Id);

        using var other = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await SignInAsync(other, "admin@microsoft.com");
        var notMine = await other.GetFromJsonAsync<SubscriptionSummary[]>("api/my-subscriptions");
        Assert.AreEqual(0, notMine!.Length);
    }

    private static async Task SignInAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var signIn = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(signIn!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", signIn.Token);
    }

    private sealed class MaxioHandler(bool loseWriteResponses) : HttpMessageHandler
    {
        private const string Product = """{"handle":"test-plan","name":"Test Plan","price_in_cents":2900,"interval":1,"interval_unit":"month"}""";
        private string? _customerReference;
        private string? _subscriptionReference;
        private int _customerCreates;
        private int _subscriptionCreates;

        public int CustomerCreates => _customerCreates;
        public int SubscriptionCreates => _subscriptionCreates;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("maxio.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            switch (path)
            {
                case "/billing/product_families/handle:test-family/products.json":
                    return Response($$"""[{"product":{{Product}}}]""");
                case "/billing/site.json":
                    return Response("""{"site":{"currency":"USD","relationship_invoicing_enabled":true,"test":true}}""");
                case "/billing/customers/lookup.json":
                    var customerReference = Volatile.Read(ref _customerReference);
                    return customerReference is not null && query == $"?reference={customerReference}"
                        ? Response(Customer(customerReference))
                        : Missing();
                case "/billing/customers.json" when request.Method == HttpMethod.Post:
                    Interlocked.Increment(ref _customerCreates);
                    using (var json = await ReadBodyAsync(request, ct))
                    {
                        var reference = json.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                        await Task.Delay(120, ct);
                        Volatile.Write(ref _customerReference, reference);
                        return Committed(Customer(reference));
                    }
                case "/billing/subscriptions/lookup.json":
                    var subscriptionReference = Volatile.Read(ref _subscriptionReference);
                    return subscriptionReference is not null && query == $"?reference={subscriptionReference}"
                        ? Response(Subscription(subscriptionReference))
                        : Missing();
                case "/billing/subscriptions.json" when request.Method == HttpMethod.Post:
                    Interlocked.Increment(ref _subscriptionCreates);
                    using (var json = await ReadBodyAsync(request, ct))
                    {
                        var enrollment = json.RootElement.GetProperty("subscription");
                        Assert.AreEqual(3, enrollment.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual("test-plan", enrollment.GetProperty("product_handle").GetString());
                        Assert.AreEqual("remittance", enrollment.GetProperty("payment_collection_method").GetString());
                        var reference = enrollment.GetProperty("reference").GetString()!;
                        await Task.Delay(120, ct);
                        Volatile.Write(ref _subscriptionReference, reference);
                        return Committed(Subscription(reference));
                    }
                case "/billing/customers/3/subscriptions.json":
                    var mine = Volatile.Read(ref _subscriptionReference);
                    return Response(mine is null ? "[]" : $"[{Subscription(mine)}]");
                default:
                    throw new AssertFailedException($"Unexpected SDK request {request.Method} {path}");
            }
        }

        private static async Task<JsonDocument> ReadBodyAsync(HttpRequestMessage request, CancellationToken ct) =>
            JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));

        private HttpResponseMessage Committed(string json) => loseWriteResponses
            ? throw new HttpRequestException("Test disconnected after the write committed.")
            : Response(json);

        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound);

        private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };

        private static string Customer(string reference) => $$$"""{"customer":{"id":3,"reference":"{{{reference}}}"}}""";

        private static string Subscription(string reference) => $$$"""
            {"subscription":{"id":7,"reference":"{{{reference}}}","customer":{"id":3},"product":{{{Product}}},"product_price_in_cents":2900,"currency":"USD","state":"active","next_assessment_at":"2027-01-31T01:00:00Z"}}
            """;
    }
}
