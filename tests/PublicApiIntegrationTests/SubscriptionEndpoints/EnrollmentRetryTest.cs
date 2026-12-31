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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class EnrollmentRetryTest
{
    [DataTestMethod]
    [DataRow(true, HttpStatusCode.OK)]
    [DataRow(false, HttpStatusCode.Conflict)]
    public async Task RetryLooksUpMaxioWithoutResendingAnUncertainCreate(bool committed, HttpStatusCode retryStatus)
    {
        using var maxio = new MaxioWithLostResponse(committed);
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = "fake-test-key",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = "https://maxio.example.invalid/billing"
            }));
            builder.ConfigureServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        using var signIn = await client.PostAsJsonAsync("/api/authenticate", new
        {
            username = "demouser@microsoft.com",
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        signIn.EnsureSuccessStatusCode();
        var authentication = await signIn.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication.GetProperty("token").GetString());

        var request = new { planHandle = maxio.PlanHandle };
        using var first = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);
        using var retry = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(retryStatus, retry.StatusCode);
        if (committed)
        {
            var enrollment = await retry.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(42, enrollment.GetProperty("id").GetInt32());
            Assert.AreEqual(1500, enrollment.GetProperty("priceInCents").GetInt32());
        }

        Assert.AreEqual(1, maxio.Creates);
    }

    private sealed class MaxioWithLostResponse : HttpMessageHandler
    {
        private readonly bool _committed;
        private string? _customerReference;
        private string? _subscriptionReference;

        public int Creates { get; private set; }
        public string PlanHandle { get; } = "test-plan-" + Guid.NewGuid().ToString("N");

        public MaxioWithLostResponse(bool committed) => _committed = committed;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("maxio.example.invalid", request.RequestUri!.Host);
            Assert.AreEqual(new AuthenticationHeaderValue("Basic", "ZmFrZS10ZXN0LWtleTp4"), request.Headers.Authorization);
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);

            switch (request.RequestUri.AbsolutePath)
            {
                case "/billing/subscriptions/lookup.json":
                    return _subscriptionReference is not null && query["reference"] == _subscriptionReference
                        ? Json(new
                        {
                            subscription = new
                            {
                                id = 42,
                                state = "active",
                                product = new { handle = PlanHandle, name = "Test Plan", interval = 1, interval_unit = "month" },
                                customer = new { id = 7, reference = _customerReference },
                                product_price_in_cents = 1500,
                                currency = "USD",
                                next_assessment_at = "2027-01-01T00:00:00Z",
                                reference = _subscriptionReference
                            }
                        })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/billing/product_families/handle:test-family/products.json":
                    return Json(new[]
                    {
                        new { product = new { handle = PlanHandle, name = "Test Plan", require_credit_card = false } }
                    });
                case "/billing/site.json":
                    return Json(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
                case "/billing/customers/lookup.json":
                    _customerReference = query["reference"];
                    return Json(new { customer = new { id = 7, reference = _customerReference } });
                case "/billing/subscriptions.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
                    var subscription = body.GetProperty("subscription");
                    Assert.AreEqual(7, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual(PlanHandle, subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    Creates++;
                    if (_committed)
                    {
                        _subscriptionReference = subscription.GetProperty("reference").GetString();
                    }

                    throw new HttpRequestException("Simulated connection loss.");
                default:
                    throw new AssertFailedException($"Unexpected Maxio operation {request.Method} {request.RequestUri.AbsolutePath}");
            }
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
