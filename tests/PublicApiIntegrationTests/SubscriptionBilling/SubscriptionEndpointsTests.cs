using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionBilling;

[TestClass]
public class SubscriptionEndpointsTests
{
    private const string PlanJson = """
        {"product":{"id":1,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month","archived_at":null,"require_credit_card":false}}
        """;
    private const string CustomerJson = """
        {"customer":{"id":123,"reference":"eshop-user:user-1","email":"user@example.com"}}
        """;
    private const string SubscriptionJson = """
        {"subscription":{"id":456,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2027-01-17T20:36:41+05:00","reference":"eshop-sub:user-1","product":{"id":1,"name":"Pro Plan","handle":"eshop-pro"},"customer":{"id":123}}}
        """;

    [TestMethod]
    public async Task SubscriptionFlow_WorksEndToEndAgainstConfiguredBaseUrl()
    {
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/product_families/"))
            {
                return Json(HttpStatusCode.OK, "[" + PlanJson + "]");
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/customers.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, CustomerJson);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/customers/123/subscriptions.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, "[" + SubscriptionJson + "]");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var factory = CreateFactory(handler);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        var anonymousResponse = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var plansResponse = await client.GetAsync("/api/subscription-plans");
        plansResponse.EnsureSuccessStatusCode();
        using (var plansJson = JsonDocument.Parse(await plansResponse.Content.ReadAsStringAsync()))
        {
            var plans = plansJson.RootElement.GetProperty("plans");
            Assert.AreEqual(1, plans.GetArrayLength());
            Assert.AreEqual("eshop-pro", plans[0].GetProperty("handle").GetString());
            Assert.AreEqual(29900, plans[0].GetProperty("priceInCents").GetInt64());
            Assert.IsFalse(plansJson.RootElement.GetProperty("truncated").GetBoolean());
        }

        var content = new StringContent("{}", Encoding.UTF8, "application/json");
        var firstResponse = await client.PostAsync("/api/subscriptions", content);
        Assert.AreEqual(HttpStatusCode.Created, firstResponse.StatusCode);
        using (var firstJson = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync()))
        {
            var subscription = firstJson.RootElement.GetProperty("subscription");
            Assert.AreEqual(456, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(29900, subscription.GetProperty("priceInCents").GetInt64());
            Assert.IsFalse(firstJson.RootElement.GetProperty("alreadySubscribed").GetBoolean());
        }

        var secondResponse = await client.PostAsync("/api/subscriptions", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        using (var secondJson = JsonDocument.Parse(await secondResponse.Content.ReadAsStringAsync()))
        {
            Assert.IsTrue(secondJson.RootElement.GetProperty("alreadySubscribed").GetBoolean());
            Assert.AreEqual(456, secondJson.RootElement.GetProperty("subscription").GetProperty("id").GetInt32());
        }

        var myResponse = await client.GetAsync("/api/my-subscriptions");
        myResponse.EnsureSuccessStatusCode();
        using (var myJson = JsonDocument.Parse(await myResponse.Content.ReadAsStringAsync()))
        {
            var subscriptions = myJson.RootElement.GetProperty("subscriptions");
            Assert.AreEqual(1, subscriptions.GetArrayLength());
            Assert.AreEqual(456, subscriptions[0].GetProperty("id").GetInt32());
        }

        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json", StringComparison.Ordinal)));
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json", StringComparison.Ordinal)));
        Assert.IsTrue(handler.Requests.All(r => r.RequestUri!.Host == "maxio.test"));
    }

    private static WebApplicationFactory<Program> CreateFactory(HttpMessageHandler handler)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = "test-api-key",
                    ["Maxio:Subdomain"] = "ignored-when-base-url-is-set",
                    ["Maxio:ProductFamilyHandle"] = "test-family",
                    ["Maxio:BaseUrl"] = "https://maxio.test"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
