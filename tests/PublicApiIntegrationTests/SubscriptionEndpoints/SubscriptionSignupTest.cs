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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionSignupTest
{
    [TestMethod]
    public async Task AmbiguousSignupIsReconciledWithoutSendingACreateAgain()
    {
        using var maxio = new DelayedConfirmationHandler();
        using var factory = new SignupApiFactory(maxio);
        using var api = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await ApiTokenHelper.GetNormalUserTokenAsync(api));

        var request = new CreateSubscriptionRequest { PlanHandle = "test-plan" };
        using var failed = await api.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode, await failed.Content.ReadAsStringAsync());

        using var retry = await api.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.Conflict, retry.StatusCode, await retry.Content.ReadAsStringAsync());

        maxio.ConfirmationAvailable = true;
        using var replay = await api.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode, await replay.Content.ReadAsStringAsync());
        var enrollment = await replay.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(23L, enrollment?.Id);
        Assert.AreEqual(1, maxio.CreateRequests);
    }

    private sealed class SignupApiFactory(HttpMessageHandler maxio) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["environment"] = "Testing",
                ["Maxio:ApiKey"] = Guid.NewGuid().ToString("N"),
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = "https://billing.example.test/v1"
            }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureTestServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
    }

    private sealed class DelayedConfirmationHandler : HttpMessageHandler
    {
        private const string ProductJson = """
            {"handle":"test-plan","name":"Test plan","price_in_cents":2900,"interval":1,"interval_unit":"month",
             "product_family":{"id":7,"handle":"test-family"}}
            """;

        public bool ConfirmationAvailable { get; set; }
        public int CreateRequests { get; private set; }
        private string? _signupReference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.IsTrue(uri.Host == "billing.example.test", "Maxio client did not use the configured override.");
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            QueryHelpers.ParseQuery(uri.Query).TryGetValue("reference", out var referenceParameter);
            var reference = referenceParameter.ToString();
            switch (uri.AbsolutePath)
            {
                case "/v1/customers/lookup.json":
                    return Json($$$"""{"customer":{"id":12,"reference":"{{{reference}}}"}}""");
                case "/v1/products/handle/test-plan.json":
                    return Json($$"""{"product":{{ProductJson}}}""");
                case "/v1/site.json":
                    return Json("""{"site":{"currency":"USD","relationship_invoicing_enabled":true}}""");
                case "/v1/subscriptions.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    CreateRequests++;
                    using (var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var subscription = json.RootElement.GetProperty("subscription");
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        _signupReference = subscription.GetProperty("reference").GetString();
                    }
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                case "/v1/subscriptions/lookup.json" when ConfirmationAvailable:
                    Assert.AreEqual(_signupReference, reference);
                    return Json($$$"""
                        {"subscription":{"id":23,"reference":"{{{reference}}}","state":"active","currency":"USD",
                         "product_price_in_cents":2900,"customer":{"id":12},"product":{{{ProductJson}}},
                         "next_assessment_at":"2027-02-01T00:00:00Z"}}
                        """);
                case "/v1/subscriptions/lookup.json":
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                default:
                    throw new AssertFailedException($"Unexpected Maxio operation {request.Method} {uri.AbsolutePath}");
            }
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
    }
}
