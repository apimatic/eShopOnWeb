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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTest
{
    [TestMethod]
    public async Task ReconcilesLostWriteResponsesAndRejectsAConcurrentDuplicate()
    {
        var upstream = new BillingHandler();
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = "stub",
                    ["Maxio:Subdomain"] = "unused",
                    ["Maxio:ProductFamilyHandle"] = "other-family",
                    ["Maxio:BaseUrl"] = "https://billing.example.test/proxy/"
                }));
            builder.ConfigureServices(services => services.AddHttpClient("MaxioBilling")
                .ConfigurePrimaryHttpMessageHandler(() => upstream));
        });
        using var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        await AuthenticateAsync(client, "demouser@microsoft.com");

        var plans = await client.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans");
        Assert.AreEqual("starter", plans!.Plans[0].Handle);
        Assert.AreEqual("EUR", plans.Plans[0].Currency);
        var invalid = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest { PlanHandle = "wrong" });
        Assert.AreEqual(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.AreEqual(0, upstream.CustomerWrites);

        var signup = new SubscribeRequest { PlanHandle = "starter" };
        var first = client.PostAsJsonAsync("api/subscriptions", signup);
        await upstream.CustomerWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        HttpResponseMessage duplicate;
        try
        {
            duplicate = await client.PostAsJsonAsync("api/subscriptions", signup);
        }
        finally
        {
            upstream.ReleaseCustomerWrite.TrySetResult();
        }

        Assert.AreEqual(HttpStatusCode.Conflict, duplicate.StatusCode);
        var recovered = await first;
        Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode);
        var enrollment = await recovered.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.AreEqual(68, enrollment!.Id);
        Assert.AreEqual(1200L, enrollment.PriceInCents);
        Assert.AreEqual("active", enrollment.State);
        Assert.IsNotNull(enrollment.NextBillingAt);

        var replay = await client.PostAsJsonAsync("api/subscriptions", signup);
        Assert.AreEqual(enrollment, await replay.Content.ReadFromJsonAsync<SubscriptionDto>());
        var mine = await client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(enrollment, mine!.Subscriptions[0]);

        await AuthenticateAsync(client, "admin@microsoft.com");
        var other = await client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, other!.Subscriptions.Count);
        Assert.AreEqual(1, upstream.CustomerWrites);
        Assert.AreEqual(1, upstream.SubscriptionWrites);
    }

    private static async Task AuthenticateAsync(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public TaskCompletionSource CustomerWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCustomerWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CustomerWrites;
        public int SubscriptionWrites;
        private volatile string? _customerReference;
        private volatile string? _subscriptionReference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.test", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            switch (request.Method.Method, path)
            {
                case ("GET", "/proxy/site.json"):
                    return Json(new { site = new { currency = "EUR" } });
                case ("GET", "/proxy/product_families/handle:other-family/products.json"):
                    return Json(new[] { new { product = new
                    {
                        handle = "starter", name = "Starter", price_in_cents = 1200, interval = 1, interval_unit = "month"
                    } } });
                case ("GET", "/proxy/customers/lookup.json"):
                    return _customerReference is { } customer && uri.Query == "?reference=" + customer
                        ? Json(new { customer = Customer(customer) })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("GET", "/proxy/subscriptions/lookup.json"):
                    return _subscriptionReference is { } subscription && uri.Query == "?reference=" + subscription
                        ? Json(Subscription(subscription))
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("GET", "/proxy/customers/17/subscriptions.json"):
                    return Json(new[] { Subscription(_subscriptionReference!) });
                case ("POST", "/proxy/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    var newCustomer = await ReadBodyAsync(request, "customer", cancellationToken);
                    CustomerWriteStarted.TrySetResult();
                    await ReleaseCustomerWrite.Task.WaitAsync(cancellationToken);
                    _customerReference = newCustomer.GetProperty("reference").GetString();
                    throw new HttpRequestException("Connection lost after creating customer");
                case ("POST", "/proxy/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionWrites);
                    var newSubscription = await ReadBodyAsync(request, "subscription", cancellationToken);
                    Assert.AreEqual(17, newSubscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("starter", newSubscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", newSubscription.GetProperty("payment_collection_method").GetString());
                    _subscriptionReference = newSubscription.GetProperty("reference").GetString();
                    throw new HttpRequestException("Connection lost after creating subscription");
                default:
                    throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
            }
        }

        private static async Task<JsonElement> ReadBodyAsync(HttpRequestMessage request, string property,
            CancellationToken cancellationToken)
        {
            var json = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
            return json.GetProperty(property);
        }

        private static object Customer(string reference) => new { id = 17, reference };

        private object Subscription(string reference) => new { subscription = new
        {
            id = 68, reference, customer = Customer(_customerReference!),
            product = new { handle = "starter", name = "Starter" },
            product_price_in_cents = 1200, currency = "EUR", state = "active",
            next_assessment_at = "2030-07-01T00:00:00Z"
        } };

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
