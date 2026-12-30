using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string PlansJson = """[ { "product": { "id": 1, "handle": "eshop-pro", "name": "Pro Plan", "price_in_cents": 29900, "interval": 1, "interval_unit": "month" } } ]""";
    private const string CustomerJson = """{ "customer": { "id": 7, "reference": "demouser@microsoft.com" } }""";
    private const string SubscriptionsJson = """
        [ { "subscription": { "id": 10, "state": "active", "product_price_in_cents": 29900, "currency": "USD",
            "next_assessment_at": "2027-01-30T12:00:00+00:00",
            "product": { "id": 1, "handle": "eshop-pro", "name": "Pro Plan" } } } ]
        """;

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/10/switch")]
    [DataRow("POST", "api/subscriptions/10/cancel")]
    public async Task RequiresBearerToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? new StringContent("{}", Encoding.UTF8, "application/json") : null,
        };

        var response = await ProgramTest.NewClient.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_WithoutPlanHandle_IsBadRequest()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnsTheCallersSubscriptionsFromMaxio()
    {
        using var factory = FactoryWithMaxio(request => request.RequestUri!.AbsolutePath switch
        {
            "/customers/lookup.json" => Json(HttpStatusCode.OK, CustomerJson),
            "/customers/7/subscriptions.json" => Json(HttpStatusCode.OK, SubscriptionsJson),
            var other => throw new InvalidOperationException("Unexpected Maxio call " + other),
        });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var first = json.RootElement.GetProperty("subscriptions")[0];
        Assert.AreEqual(10, first.GetProperty("id").GetInt32());
        Assert.AreEqual("eshop-pro", first.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", first.GetProperty("state").GetString());
        Assert.AreEqual(299m, first.GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlan_IsBadRequestWithoutCallingMaxioWrites()
    {
        using var factory = FactoryWithMaxio(request => request.RequestUri!.AbsolutePath.EndsWith("/products.json")
            ? Json(HttpStatusCode.OK, PlansJson)
            : throw new InvalidOperationException("Unexpected Maxio call " + request.RequestUri));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions",
            new StringContent("""{ "planHandle": "not-offered" }""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Cancel_SomeoneElsesSubscription_IsNotFound()
    {
        using var factory = FactoryWithMaxio(request => request.RequestUri!.AbsolutePath switch
        {
            "/customers/lookup.json" => Json(HttpStatusCode.OK, CustomerJson),
            "/customers/7/subscriptions.json" => Json(HttpStatusCode.OK, SubscriptionsJson),
            var other => throw new InvalidOperationException("Unexpected Maxio call " + other),
        });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions/999/cancel", null);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow("api/my-subscriptions")]
    [DataRow("api/subscription-plans")]
    public async Task MaxioUnreachable_IsServiceUnavailable_WithoutLeakingDetails(string path)
    {
        using var factory = FactoryWithMaxio(_ => throw new HttpRequestException("connection refused (internal detail)"));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse(body.Contains("internal detail"));
        Assert.IsFalse(body.Contains("maxio.invalid"));
    }

    private static WebApplicationFactory<Program> FactoryWithMaxio(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(responder))));

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
