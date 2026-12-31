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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class EnrollmentRetryTest
{
    [TestMethod]
    public async Task RetryAfterLostCreateResponseReconcilesWithoutCreatingAgain()
    {
        using var maxio = new DelayedMaxio();
        using var api = new WebApplicationFactory<SubscribeEndpoint>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = "stub-api-key",
                    ["Maxio:Subdomain"] = "unused",
                    ["Maxio:ProductFamilyHandle"] = "stub-family",
                    ["Maxio:BaseUrl"] = "https://billing.invalid/override"
                }));
            builder.ConfigureServices(services => services.AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
        using var client = api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var login = await client.PostAsJsonAsync("/api/authenticate", new AuthenticateRequest
        {
            Username = "demouser@microsoft.com", Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        login.EnsureSuccessStatusCode();
        var authentication = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication?.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication!.Token);

        var request = new SubscribeRequest { PlanHandle = "stub-plan" };
        using var lostResponse = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.BadGateway, lostResponse.StatusCode);

        using var unconfirmed = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, unconfirmed.StatusCode);

        maxio.SubscriptionVisible = true;
        using var replay = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var subscription = (await replay.Content.ReadFromJsonAsync<SubscriptionDetails>())!;
        Assert.AreEqual(41L, subscription.Id);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    private sealed class DelayedMaxio : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        private static readonly object Product = new
        {
            handle = "stub-plan", name = "Test plan", price_in_cents = 500, interval = 1,
            interval_unit = "month", require_credit_card = false
        };

        public bool SubscriptionVisible { get; set; }
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            switch (uri.AbsolutePath)
            {
                case "/override/customers/lookup.json" when _customerReference is null:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/override/customers/lookup.json":
                    Assert.AreEqual(_customerReference, QueryHelpers.ParseQuery(uri.Query)["reference"].ToString());
                    return Reply(HttpStatusCode.OK, new { customer = new { id = 42, reference = _customerReference } });
                case "/override/product_families/handle:stub-family/products.json":
                    return Reply(HttpStatusCode.OK, new[] { new { product = Product } });
                case "/override/site.json":
                    return Reply(HttpStatusCode.OK, new { site = new { id = 3, currency = "USD", relationship_invoicing_enabled = true } });
                case "/override/customers.json":
                    CustomerWrites++;
                    using (var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken))
                    {
                        _customerReference = body!.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                    }
                    return Reply(HttpStatusCode.Created, new { customer = new { id = 42, reference = _customerReference } });
                case "/override/subscriptions.json":
                    SubscriptionWrites++;
                    using (var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken))
                    {
                        var subscription = body!.RootElement.GetProperty("subscription");
                        Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        _subscriptionReference = subscription.GetProperty("reference").GetString();
                    }
                    throw new HttpRequestException("Simulated loss of the create response");
                case "/override/customers/42/subscriptions.json" when SubscriptionVisible:
                    return Reply(HttpStatusCode.OK, new[]
                    {
                        new { subscription = new { id = 41, state = "active", product_price_in_cents = 500, currency = "USD",
                            product = Product, reference = _subscriptionReference, customer = new { id = 42, reference = _customerReference } } }
                    });
                case "/override/customers/42/subscriptions.json":
                    return Reply(HttpStatusCode.OK, Array.Empty<object>());
                default:
                    throw new AssertFailedException($"Unexpected Maxio request {request.Method} {uri.AbsolutePath}");
            }
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };
    }
}
