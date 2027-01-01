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
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class CreateSubscriptionEndpointTest
{
    [TestMethod]
    public async Task ReconcilesDuplicateWriteByReferenceAndReusesSubscriptionOnReplay()
    {
        using var maxio = new ConcurrentSignupHandler();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "fixture-key";
                    options.Subdomain = "unused";
                    options.ProductFamilyHandle = "fixture-family";
                    options.BaseUrl = "https://maxio.example.test/billing";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => maxio);
            });
        });

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var login = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var auth = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth?.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);

        var signup = new SubscribeRequest { PlanHandle = "fixture-plan" };
        using var conflict = await client.PostAsJsonAsync("api/subscriptions", signup);
        using var replay = await client.PostAsJsonAsync("api/subscriptions", signup);
        Assert.AreEqual(HttpStatusCode.OK, conflict.StatusCode, await conflict.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode, await replay.Content.ReadAsStringAsync());
        var details = await conflict.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(10L, details!.Id);
        Assert.AreEqual(details, await replay.Content.ReadFromJsonAsync<SubscriptionDetails>());
        Assert.AreEqual(1, maxio.SubscriptionPosts);
    }

    private sealed class ConcurrentSignupHandler : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        internal int SubscriptionPosts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("maxio.example.test", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            QueryHelpers.ParseQuery(uri.Query).TryGetValue("reference", out var queryReference);
            var reference = queryReference.ToString();
            switch (uri.AbsolutePath)
            {
                case "/billing/subscriptions/lookup.json":
                    if (_subscriptionReference is null)
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }

                    Assert.AreEqual(_subscriptionReference, reference);
                    return JsonResponse(new
                    {
                        subscription = new
                        {
                            id = 10, reference, state = "active", currency = "USD", product_price_in_cents = 2100,
                            current_period_ends_at = "2027-02-01T00:00:00Z",
                            customer = new { id = 20, reference = _customerReference }, product = Product()
                        }
                    });
                case "/billing/products/handle/fixture-plan.json":
                    return JsonResponse(new { product = Product() });
                case "/billing/customers/lookup.json":
                    _customerReference = reference;
                    return JsonResponse(new { customer = new { id = 20, reference } });
                case "/billing/subscriptions.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    SubscriptionPosts++;
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var subscription = body.RootElement.GetProperty("subscription");
                        _subscriptionReference = subscription.GetProperty("reference").GetString();
                        Assert.IsFalse(string.IsNullOrWhiteSpace(_subscriptionReference));
                        Assert.AreEqual(_subscriptionReference, body.RootElement.GetProperty("uniqueness_token").GetString());
                        Assert.AreEqual(20L, subscription.GetProperty("customer_id").GetInt64());
                    }

                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                default:
                    throw new AssertFailedException($"Unexpected billing route {uri.AbsolutePath}");
            }
        }

        private static object Product() => new
        {
            handle = "fixture-plan", name = "Fixture Plan", price_in_cents = 2100, interval = 1,
            interval_unit = "month", product_family = new { handle = "fixture-family" }
        };

        private static HttpResponseMessage JsonResponse<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
