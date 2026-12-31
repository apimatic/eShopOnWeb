using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SubscribeWaitsForAnExistingOrConcurrentEnrollment(bool alreadyPending)
    {
        using var gateway = new PendingMaxioEnrollment(alreadyPending);
        using var application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = Guid.NewGuid().ToString("N"),
                    ["Maxio:BaseUrl"] = "https://billing.example.invalid/provider",
                    ["Maxio:ProductFamilyHandle"] = "test-catalog"
                }));
            builder.ConfigureServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => gateway));
        });
        using var client = application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var anonymous = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "standard" });
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var signIn = await client.PostAsJsonAsync("/api/authenticate",
            new { username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await signIn.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(auth.GetProperty("result").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());

        // Capture the server-assigned customer reference before testing the subscription race.
        using var account = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, account.StatusCode, await account.Content.ReadAsStringAsync());

        using var enrollment = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "standard" });
        Assert.AreEqual(HttpStatusCode.OK, enrollment.StatusCode, await enrollment.Content.ReadAsStringAsync());
        var subscription = await enrollment.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(87, subscription.GetProperty("id").GetInt32());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(1250, subscription.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(PendingMaxioEnrollment.NextBillingDate, subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
        Assert.AreEqual(alreadyPending ? 0 : 1, gateway.CreateRequests);
    }

    private sealed class PendingMaxioEnrollment(bool alreadyPending) : HttpMessageHandler
    {
        private const string BasePath = "/provider";
        public static readonly DateTimeOffset NextBillingDate = new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private readonly object _product = new { handle = "standard", name = "Standard", interval = 1,
            interval_unit = "month", price_in_cents = 1250, require_credit_card = false };
        private string? _customerReference;
        private string? _subscriptionReference;
        private int _lookups;
        public int CreateRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.invalid", uri.Host);
            QueryHelpers.ParseQuery(uri.Query).TryGetValue("reference", out var referenceValue);
            var reference = referenceValue.ToString();
            switch (uri.AbsolutePath)
            {
                case BasePath + "/customers/lookup.json":
                    _customerReference ??= reference;
                    Assert.AreEqual(_customerReference, reference);
                    return Json(new { customer = Customer() });
                case BasePath + "/customers/7/subscriptions.json":
                    return Json(Array.Empty<object>());
                case BasePath + "/product_families/handle:test-catalog/products.json":
                    return Json(new[] { new { product = _product } });
                case BasePath + "/subscriptions/lookup.json":
                    _subscriptionReference ??= reference;
                    Assert.AreEqual(_subscriptionReference, reference);
                    var lookup = ++_lookups;
                    if (!alreadyPending && lookup == 1)
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }
                    return Subscription(lookup == (alreadyPending ? 1 : 2));
                case BasePath + "/subscriptions.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    CreateRequests++;
                    var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var body = payload.GetProperty("subscription");
                    Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                    Assert.AreEqual(_subscriptionReference, body.GetProperty("reference").GetString());
                    Assert.AreEqual(7, body.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("standard", body.GetProperty("product_handle").GetString());
                    return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                default:
                    throw new AssertFailedException($"Unexpected Maxio request path {uri.AbsolutePath}");
            }
        }

        private object Customer() => new { id = 7, reference = _customerReference };

        private HttpResponseMessage Subscription(bool pending) => Json(new
        {
            subscription = new
            {
                id = 87,
                reference = _subscriptionReference,
                state = pending ? "pending" : "active",
                next_assessment_at = pending ? (DateTimeOffset?)null : NextBillingDate,
                currency = "USD",
                product_price_in_cents = 1250,
                customer = Customer(),
                product = _product
            }
        });

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
