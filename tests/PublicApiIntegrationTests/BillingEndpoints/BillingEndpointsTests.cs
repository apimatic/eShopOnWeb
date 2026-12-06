using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Drives the billing endpoints through the real app with the HTTP transport of the Maxio SDK client replaced
/// (the SDK's own seam), to check the failure paths the sandbox cannot produce on demand.
/// The live behaviour is verified against the Maxio sandbox separately.
/// </summary>
[TestClass]
public class BillingEndpointsTests
{
    private const string ME = "eshop:demouser@microsoft.com";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;
        public List<string> Calls { get; } = new();

        public StubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var key = $"{request.Method} {request.RequestUri!.AbsolutePath}";
            Calls.Add(key);
            var response = _responder(request, Calls.FindAll(c => c == key).Count);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string Sub(string state, string reference = ME, string handle = "plan-a") =>
        "{\"subscription\":{\"id\":42,\"state\":\"" + state + "\",\"balance_in_cents\":0,"
        + "\"next_assessment_at\":\"2099-01-01T00:00:00Z\","
        + "\"customer\":{\"id\":7,\"reference\":\"" + reference + "\"},"
        + "\"product\":{\"id\":5,\"handle\":\"" + handle + "\",\"name\":\"Plan\"}}}";

    private static HttpClient ClientWith(StubHandler stub)
    {
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ApiKey", "test-key");
            builder.UseSetting("Maxio:Subdomain", "test-site");
            builder.UseSetting("Maxio:Environment", "us");
            builder.ConfigureServices(s => s
                .AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => stub));
        });
        return app.CreateClient();
    }

    private static async Task<HttpClient> SignedIn(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("api/authenticate", new { username = "demouser@microsoft.com", password = "Pass@word1" });
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task Cancel_AlreadyCanceledByAnotherRequest_AnswersWithWhatTheReReadFound()
    {
        var stub = new StubHandler((req, n) => (req.Method.Method, req.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/subscriptions/42.json") => Json(HttpStatusCode.OK, Sub(n == 1 ? "active" : "canceled")),
            ("DELETE", "/subscriptions/42.json") => Json(HttpStatusCode.UnprocessableEntity, """{"errors":["The subscription is already canceled"]}"""),
            _ => Json(HttpStatusCode.NotFound, "{}"),
        });
        var client = await SignedIn(ClientWith(stub));

        var response = await client.PostAsync("api/subscriptions/42/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "\"state\":\"canceled\"");
    }

    [TestMethod]
    public async Task Subscription_OfAnotherCustomer_IsNotFound()
    {
        var stub = new StubHandler((req, _) => Json(HttpStatusCode.OK, Sub("active", reference: "eshop:someone@else.com")));
        var client = await SignedIn(ClientWith(stub));

        var response = await client.GetAsync("api/subscriptions/42");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task Pause_ConnectionDropsAfterWrite_SettlesByReReadingTheSubscription()
    {
        // after the dropped POST the provider reports the subscription paused: the write had landed
        var calls = 0;
        var stub = new StubHandler((req, n) =>
        {
            if (req.Method == HttpMethod.Post) { calls++; throw new HttpRequestException("connection reset"); }
            return Json(HttpStatusCode.OK, Sub(calls > 0 ? "on_hold" : "active"));
        });
        var client = await SignedIn(ClientWith(stub));

        var response = await client.PostAsync("api/subscriptions/42/pause", null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "on_hold");
        Assert.AreEqual(1, calls, "the SDK must not resend the POST");
    }

    [TestMethod]
    public async Task Plans_RequireSignIn()
    {
        var client = ClientWith(new StubHandler((_, _) => Json(HttpStatusCode.OK, "[]")));
        var response = await client.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminEndpoints_RejectShoppers()
    {
        var client = await SignedIn(ClientWith(new StubHandler((_, _) => Json(HttpStatusCode.OK, "{}"))));
        var response = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, catalogBrandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
