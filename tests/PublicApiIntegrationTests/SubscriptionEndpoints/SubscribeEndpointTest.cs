using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest
{
    [TestMethod]
    public async Task RecoversDuplicateSubmissionAndWaitsForMaxioToConfirmEnrollment()
    {
        using var maxio = new DuplicateSignupHandler();
        using var billingHttp = new HttpClient(maxio, disposeHandler: false);
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-placeholder",
            BaseUrl = "https://billing.example/billing/v1",
            ProductFamilyHandle = "test-family"
        });
        using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddSingleton(new MaxioClient(billingHttp, options))));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        using var authResponse = await client.PostAsJsonAsync("/api/authenticate",
            new { username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        authResponse.EnsureSuccessStatusCode();
        var authentication = await authResponse.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication?.Result == true);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication!.Token);

        var request = new { planHandle = "test-plan" };
        using var recovered = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode);
        var subscription = await recovered.Content.ReadFromJsonAsync<SubscriptionSummary>();
        Assert.AreEqual(101L, subscription?.Id);
        Assert.AreEqual("test-plan", subscription?.PlanHandle);
        Assert.AreEqual(1234L, subscription?.PriceInCents);
        Assert.AreEqual("active", subscription?.State);
        Assert.IsNotNull(subscription?.NextBillingDate);

        using var replay = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(subscription, await replay.Content.ReadFromJsonAsync<SubscriptionSummary>());
        Assert.AreEqual(1, maxio.SignupAttempts);
    }

    private sealed class DuplicateSignupHandler : HttpMessageHandler
    {
        private static readonly object Product = new
        {
            handle = "test-plan", name = "Test plan", price_in_cents = 1234,
            interval = 1, interval_unit = "month", require_credit_card = false
        };

        private int _subscriptionLookups;
        private string? _subscriptionReference;

        public int SignupAttempts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);

            switch (uri.AbsolutePath)
            {
                case "/billing/v1/customers/lookup.json":
                    return Json(new { customer = new { id = 42, reference = ReferenceFrom(uri) } });
                case "/billing/v1/product_families/handle:test-family/products.json":
                    return Json(new[] { new { product = Product } });
                case "/billing/v1/subscriptions.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    using (var payload = await request.Content!.ReadFromJsonAsync<JsonDocument>(cancellationToken))
                    {
                        var signup = payload!.RootElement.GetProperty("subscription");
                        Assert.AreEqual(42, signup.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual("test-plan", signup.GetProperty("product_handle").GetString());
                        Assert.AreEqual(_subscriptionReference, signup.GetProperty("reference").GetString());
                        Assert.AreEqual(_subscriptionReference, payload.RootElement.GetProperty("uniqueness_token").GetString());
                    }
                    SignupAttempts++;
                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                case "/billing/v1/subscriptions/lookup.json":
                    var reference = ReferenceFrom(uri);
                    _subscriptionReference ??= reference;
                    Assert.AreEqual(_subscriptionReference, reference);
                    _subscriptionLookups++;
                    if (_subscriptionLookups == 1)
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }

                    var pending = _subscriptionLookups < 4;
                    return Json(new
                    {
                        subscription = new
                        {
                            id = 101, reference, customer = new { id = 42 },
                            currency = "USD", state = pending ? "pending" : "active",
                            product = Product, product_price_in_cents = 1234,
                            next_assessment_at = pending ? null : "2030-02-01T00:00:00Z"
                        }
                    });
                default:
                    throw new InvalidOperationException("Unexpected Maxio request.");
            }
        }

        private static string ReferenceFrom(Uri uri) => QueryHelpers.ParseQuery(uri.Query)["reference"].ToString();

        private static HttpResponseMessage Json<T>(T value) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
