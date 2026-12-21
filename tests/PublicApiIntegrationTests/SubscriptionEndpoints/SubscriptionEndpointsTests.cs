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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Drives the real endpoints with Maxio replaced by a stub transport (no network).</summary>
[TestClass]
public class SubscriptionEndpointsTests
{
    private sealed class MaxioStub : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();
        public bool CustomerExists, SubscriptionExists, FailCreateSubscriptionAsConnectionReset;

        public string Plan { get; init; } = "pro";
        private string Product => $$"""{"id":1,"handle":"{{Plan}}","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}""";
        private string Sub => """{"subscription":{"id":9,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2027-01-21T00:00:00+00:00","product":""" + Product.TrimEnd('}') + ""","product_family":{"handle":"test-family"}}}}""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            lock (Calls) Calls.Add($"{req.Method} {req.RequestUri!.AbsolutePath}");
            var path = req.RequestUri!.AbsolutePath;
            HttpResponseMessage Json(HttpStatusCode s, string body) => new(s) { Content = new StringContent(body, Encoding.UTF8, "application/json"), RequestMessage = req };
            if (path.Contains("/product_families/")) return Task.FromResult(Json(HttpStatusCode.OK, $"[{{\"product\":{Product}}}]"));
            if (path.EndsWith("/customers/lookup.json"))
                return Task.FromResult(CustomerExists ? Json(HttpStatusCode.OK, """{"customer":{"id":5,"reference":"r"}}""") : Json(HttpStatusCode.NotFound, "{}"));
            if (req.Method == HttpMethod.Post && path.EndsWith("/customers.json")) { CustomerExists = true; return Task.FromResult(Json(HttpStatusCode.Created, """{"customer":{"id":5}}""")); }
            if (path.EndsWith("/subscriptions/lookup.json"))
                return Task.FromResult(SubscriptionExists ? Json(HttpStatusCode.OK, Sub) : Json(HttpStatusCode.NotFound, "{}"));
            if (req.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                SubscriptionExists = true;   // Maxio acted
                if (FailCreateSubscriptionAsConnectionReset) throw new HttpRequestException("connection reset");
                return Task.FromResult(Json(HttpStatusCode.Created, Sub));
            }
            if (path.EndsWith("/subscriptions.json") || path.Contains("/customers/5/subscriptions"))
                return Task.FromResult(Json(HttpStatusCode.OK, "[" + Sub + "]"));
            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        }

        public int Count(string call) => Calls.Count(c => c == call);
    }

    private static HttpClient Client(MaxioStub stub)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
             .ConfigurePrimaryHttpMessageHandler(() => stub)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Body(string plan) => new($"{{\"planHandle\":\"{plan}\"}}", Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var client = new WebApplicationFactory<Program>().CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task SubscribeTwiceCreatesOneCustomerAndOneSubscription()
    {
        var stub = new MaxioStub { Plan = "pro-twice" };
        var client = Client(stub);

        var first = await client.PostAsync("api/subscriptions", Body("pro-twice"));
        var second = await client.PostAsync("api/subscriptions", Body("pro-twice"));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        using var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual(1, stub.Count("POST /customers.json"));
        Assert.AreEqual(1, stub.Count("POST /subscriptions.json"));

        var mine = await client.GetStringAsync("api/my-subscriptions");
        StringAssert.Contains(mine, "\"planHandle\":\"pro-twice\"");
    }

    [TestMethod]
    public async Task UnlistedPlanIsRejectedBeforeAnyWrite()
    {
        var stub = new MaxioStub();
        var response = await Client(stub).PostAsync("api/subscriptions", Body("not-offered"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task ConnectionFailureOnCreateIsReconciledNotRetried()
    {
        var stub = new MaxioStub { Plan = "pro-reset", FailCreateSubscriptionAsConnectionReset = true };
        var response = await Client(stub).PostAsync("api/subscriptions", Body("pro-reset"));

        // The write reached Maxio before the socket died: it is found by reference, never re-sent.
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, stub.Count("POST /subscriptions.json"));
        Assert.IsTrue(stub.Count("GET /subscriptions/lookup.json") >= 1);
    }
}
