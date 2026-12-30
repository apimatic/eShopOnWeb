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
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEnrollmentTest
{
    [TestMethod]
    public async Task RecoversEnrollmentWhenAnotherRequestCreatesTheCustomerAndSubscription()
    {
        using var handler = new ConcurrentEnrollmentHandler();
        using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.Configure<MaxioOptions>(options =>
            {
                options.ApiKey = "offline-fixture-key";
                options.BaseUrl = "https://billing.example.test/gateway";
                options.ProductFamilyHandle = "fixture-family";
            });
            services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => handler);
        }));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        using var signIn = await client.PostAsJsonAsync("api/authenticate", new
        {
            username = "demouser@microsoft.com",
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var auth = await signIn.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth?.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);

        using var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "fixture-plan" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var enrollment = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsNotNull(enrollment);
        Assert.AreEqual(501L, enrollment.Subscription.Id);
        Assert.AreEqual(2900L, enrollment.Subscription.PriceInCents);
        Assert.AreEqual("active", enrollment.Subscription.State);
        Assert.IsNotNull(enrollment.Subscription.NextBillingAt);
        Assert.AreEqual(1, handler.CustomerCreateAttempts);
        Assert.AreEqual(1, handler.SubscriptionCreateAttempts);
    }

    private sealed class ConcurrentEnrollmentHandler : HttpMessageHandler
    {
        public int CustomerCreateAttempts { get; private set; }
        public int SubscriptionCreateAttempts { get; private set; }
        private string? _customerReference;
        private string? _subscriptionReference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("billing.example.test", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            switch (request.Method.Method + " " + request.RequestUri.AbsolutePath)
            {
                case "GET /gateway/subscriptions/lookup.json":
                    var subscriptionReference = QueryHelpers.ParseQuery(request.RequestUri.Query)["reference"].ToString();
                    if (SubscriptionCreateAttempts == 0)
                    {
                        _subscriptionReference = subscriptionReference;
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }

                    Assert.AreEqual(_subscriptionReference, subscriptionReference);
                    return Reply(HttpStatusCode.OK, new
                    {
                        subscription = new
                        {
                            id = 501,
                            reference = _subscriptionReference,
                            customer = new { id = 101, reference = _customerReference },
                            product = new { handle = "fixture-plan", name = "Fixture Plan" },
                            product_price_in_cents = 2900,
                            currency = "USD",
                            state = "active",
                            next_assessment_at = "2030-01-05T00:00:00Z"
                        }
                    });

                case "GET /gateway/product_families/handle:fixture-family/products.json":
                    return Reply(HttpStatusCode.OK, new[] { new { product = new { handle = "fixture-plan" } } });

                case "GET /gateway/site.json":
                    return Reply(HttpStatusCode.OK, new { site = new { currency = "USD", relationship_invoicing_enabled = true } });

                case "GET /gateway/customers/lookup.json":
                    var customerReference = QueryHelpers.ParseQuery(request.RequestUri.Query)["reference"].ToString();
                    if (CustomerCreateAttempts == 0)
                    {
                        _customerReference = customerReference;
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }

                    Assert.AreEqual(_customerReference, customerReference);
                    return Reply(HttpStatusCode.OK, new { customer = new { id = 101, reference = _customerReference } });

                case "POST /gateway/customers.json":
                    CustomerCreateAttempts++;
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        Assert.AreEqual(_customerReference, body.RootElement.GetProperty("customer").GetProperty("reference").GetString());
                    }

                    return DuplicateReference();

                case "POST /gateway/subscriptions.json":
                    SubscriptionCreateAttempts++;
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var subscription = body.RootElement.GetProperty("subscription");
                        Assert.AreEqual(_subscriptionReference, subscription.GetProperty("reference").GetString());
                        Assert.AreEqual(101L, subscription.GetProperty("customer_id").GetInt64());
                        Assert.AreEqual("fixture-plan", subscription.GetProperty("product_handle").GetString());
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    }

                    return DuplicateReference();

                default:
                    throw new InvalidOperationException($"Unexpected Maxio request {request.Method} {request.RequestUri}.");
            }
        }

        private static HttpResponseMessage DuplicateReference() =>
            Reply(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference: must be unique" } });

        private static HttpResponseMessage Reply(HttpStatusCode status, object payload) => new(status)
        {
            Content = JsonContent.Create(payload)
        };
    }
}
