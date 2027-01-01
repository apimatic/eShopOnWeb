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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEnrollmentTest
{
    [TestMethod]
    public async Task EnrollmentReconcilesLostResponseWithoutPostingAgain()
    {
        using var maxio = new MaxioWithLostCreateResponse();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "fixture-key",
                    ["Maxio:Subdomain"] = "unused",
                    ["Maxio:ProductFamilyHandle"] = "sample-family",
                    ["Maxio:BaseUrl"] = "https://billing.example.test/custom/prefix"
                }));
            builder.ConfigureServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        using var auth = await client.PostAsJsonAsync("/api/authenticate",
            new AuthenticateRequest { Username = "demouser@microsoft.com", Password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = await auth.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(token?.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token!.Token);

        var request = new CreateSubscriptionRequest("sample-plan");
        using var first = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);

        using var pending = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.Conflict, pending.StatusCode);
        Assert.AreEqual(1, maxio.CreateCalls);

        maxio.SubscriptionVisible = true;
        using var reconciled = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, reconciled.StatusCode);
        var subscription = await reconciled.Content.ReadFromJsonAsync<SubscriptionResponse>();
        Assert.AreEqual(37L, subscription!.Id);
        Assert.AreEqual(1, maxio.CreateCalls);
    }

    private sealed class MaxioWithLostCreateResponse : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;

        public bool SubscriptionVisible { get; set; }
        public int CreateCalls { get; private set; }

        private static readonly object Product = new
        {
            handle = "sample-plan", name = "Sample Plan", price_in_cents = 1000,
            interval = 1, interval_unit = "month", product_family = new { handle = "sample-family" }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.test", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);

            switch (uri.AbsolutePath)
            {
                case "/custom/prefix/site.json":
                    return Json(new { site = new { id = 3, currency = "USD", test = true, relationship_invoicing_enabled = true } });
                case "/custom/prefix/product_families/handle:sample-family/products.json":
                    return Json(new[] { new { product = Product } });
                case "/custom/prefix/customers/lookup.json":
                    return _customerReference is null
                        ? new HttpResponseMessage(HttpStatusCode.NotFound)
                        : Json(new { customer = new { id = 7, reference = _customerReference } });
                case "/custom/prefix/customers.json":
                    _customerReference = await ReadReferenceAsync(request, "customer", cancellationToken);
                    return Json(new { customer = new { id = 7, reference = _customerReference } });
                case "/custom/prefix/subscriptions/lookup.json":
                    return SubscriptionVisible
                        ? Json(new
                        {
                            subscription = new
                            {
                                id = 37, reference = _subscriptionReference, state = "active",
                                product_price_in_cents = 1000, currency = "USD", payment_collection_method = "remittance",
                                product = Product, customer = new { id = 7, reference = _customerReference }
                            }
                        })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/custom/prefix/subscriptions.json":
                    CreateCalls++;
                    _subscriptionReference = await ReadReferenceAsync(request, "subscription", cancellationToken);
                    throw new HttpRequestException("Simulated loss of the upstream response after submission.");
                default:
                    throw new AssertFailedException($"Unexpected request path {uri.AbsolutePath}");
            }
        }

        private static async Task<string?> ReadReferenceAsync(HttpRequestMessage request, string envelope,
            CancellationToken cancellationToken)
        {
            using var json = await request.Content!.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken);
            return json!.RootElement.GetProperty(envelope).GetProperty("reference").GetString();
        }

        private static HttpResponseMessage Json(object payload) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };
    }
}
