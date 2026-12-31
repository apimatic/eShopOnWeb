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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEnrollmentTest
{
    [TestMethod]
    public async Task RetryAfterUncertainSignupReconcilesWithoutAnotherMaxioWrite()
    {
        using var maxio = new SignupHandler();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-placeholder",
                    ["Maxio:ProductFamilyHandle"] = "test-family",
                    ["Maxio:BaseUrl"] = "https://billing.example.test/proxy"
                }));
            builder.ConfigureTestServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        using var login = await client.PostAsJsonAsync("/api/authenticate",
            new AuthenticateRequest { Username = "demouser@microsoft.com", Password = AuthorizationConstants.DEFAULT_PASSWORD });
        login.EnsureSuccessStatusCode();
        var authentication = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication?.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication!.Token);

        var request = new CreateSubscriptionRequest("test-plan");
        using var first = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);

        using var pending = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, pending.StatusCode);

        maxio.RevealSubscription = true;
        using var replay = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var subscription = await replay.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(123L, subscription!.Id);
        Assert.AreEqual(2900L, subscription.PriceInCents);
        Assert.AreEqual(1, maxio.Writes);
    }

    private sealed class SignupHandler : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        public bool RevealSubscription { private get; set; }
        public int Writes { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("billing.example.test", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            switch (request.RequestUri.AbsolutePath)
            {
                case "/proxy/product_families/handle:test-family/products.json":
                    return JsonResponse(new[]
                    {
                        new { product = new { handle = "test-plan", name = "Test Plan", price_in_cents = 2900, interval = 1, interval_unit = "month" } }
                    });
                case "/proxy/site.json":
                    return JsonResponse(new { site = new { id = 1, currency = "USD", relationship_invoicing_enabled = true, test = true } });
                case "/proxy/customers/lookup.json":
                    _customerReference = GetReference(request.RequestUri);
                    return JsonResponse(new { customer = new { id = 42, reference = _customerReference } });
                case "/proxy/subscriptions.json" when request.Method == HttpMethod.Post:
                    Writes++;
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var signup = body.GetProperty("subscription");
                    _subscriptionReference = signup.GetProperty("reference").GetString();
                    Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
                    return new HttpResponseMessage(HttpStatusCode.BadGateway);
                case "/proxy/subscriptions/lookup.json":
                    if (!RevealSubscription || GetReference(request.RequestUri) != _subscriptionReference)
                        return new HttpResponseMessage(HttpStatusCode.NotFound);

                    return JsonResponse(new
                    {
                        subscription = new
                        {
                            id = 123,
                            state = "active",
                            product_price_in_cents = 2900,
                            currency = "USD",
                            reference = _subscriptionReference,
                            customer = new { id = 42, reference = _customerReference }
                        }
                    });
                default:
                    Assert.Fail($"Unexpected Maxio request {request.Method} {request.RequestUri.AbsolutePath}.");
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static string? GetReference(Uri uri) => QueryHelpers.ParseQuery(uri.Query)["reference"];

        private static HttpResponseMessage JsonResponse<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(value)
        };
    }
}
