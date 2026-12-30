using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionSignupTest
{
    [DataTestMethod]
    [DataRow(true, HttpStatusCode.OK)]
    [DataRow(false, HttpStatusCode.Conflict)]
    public async Task RetryAfterLostCreateResponseDoesNotSendAnotherCreate(bool committed, HttpStatusCode expectedStatus)
    {
        var maxio = new MaxioHandler(committed);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = Guid.NewGuid().ToString("N"),
                    ["Maxio:Subdomain"] = "unused-site",
                    ["Maxio:ProductFamilyHandle"] = "fixture-family",
                    ["Maxio:BaseUrl"] = "https://billing.test/maxio/"
                }));
            builder.ConfigureTestServices(services => services.AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        var authentication = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var credentials = await authentication.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(credentials.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credentials.Token);
        var request = new CreateSubscriptionRequest { PlanHandle = "fixture-plan" };

        using var first = await client.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode, await first.Content.ReadAsStringAsync());

        using var retry = await client.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(expectedStatus, retry.StatusCode);
        Assert.AreEqual(1, maxio.CreateCalls);
        if (committed)
        {
            var subscription = await retry.Content.ReadFromJsonAsync<SubscriptionDetails>();
            Assert.AreEqual(123L, subscription.Id);
            Assert.AreEqual("active", subscription.State);
        }
    }

    private sealed class MaxioHandler(bool committed) : HttpMessageHandler
    {
        private static readonly object Product = new
        {
            name = "Fixture Plan",
            handle = "fixture-plan",
            price_in_cents = 1250,
            interval = 1,
            interval_unit = "month",
            product_family = new { handle = "fixture-family" }
        };

        private string _customerReference;
        public int CreateCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri;
            Assert.AreEqual("billing.test", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization.Scheme);
            QueryHelpers.ParseQuery(uri.Query).TryGetValue("reference", out var queryReference);
            var reference = queryReference.ToString();

            switch (uri.AbsolutePath)
            {
                case "/maxio/site.json":
                    return Ok(new
                    {
                        site = new { id = committed ? 12 : 13, currency = "USD", relationship_invoicing_enabled = true }
                    });
                case "/maxio/products/handle/fixture-plan.json":
                    return Ok(new { product = Product });
                case "/maxio/customers/lookup.json":
                    _customerReference = reference;
                    return Ok(new { customer = new { id = 34, reference } });
                case "/maxio/subscriptions/lookup.json" when committed && CreateCalls > 0:
                    return Ok(new
                    {
                        subscription = new
                        {
                            id = 123,
                            state = "active",
                            reference,
                            product_price_in_cents = 1250,
                            currency = "USD",
                            next_assessment_at = "2030-01-05T13:00:00Z",
                            product = Product,
                            customer = new { id = 34, reference = _customerReference }
                        }
                    });
                case "/maxio/subscriptions/lookup.json":
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                case "/maxio/subscriptions.json" when request.Method == HttpMethod.Post:
                    CreateCalls++;
                    throw new HttpRequestException("Connection dropped after the request was sent.");
                default:
                    throw new InvalidOperationException("Unexpected Maxio test request.");
            }
        }

        private static Task<HttpResponseMessage> Ok(object content) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(content) });
    }
}
