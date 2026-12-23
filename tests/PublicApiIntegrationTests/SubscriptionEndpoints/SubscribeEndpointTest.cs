using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest
{
    [TestMethod]
    public async Task RepeatedSignupWaitsForPendingMaxioEnrollment()
    {
        var maxio = new PendingEnrollmentHandler();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:BaseUrl"] = "http://billing.example.invalid/override",
                    ["Maxio:ApiKey"] = "fixture-token"
                }));
            builder.ConfigureTestServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var shopper = await users.FindByNameAsync("demouser@microsoft.com");
        Assert.IsNotNull(shopper);
        maxio.CustomerReference = $"eshop-user-{shopper.Id}";
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        using var response = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest(" fixture-plan "));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var subscription = await response.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.IsNotNull(subscription);
        Assert.AreEqual(42L, subscription.Id);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(1499L, subscription.PriceInCents);
        Assert.IsNotNull(subscription.NextBillingAt);
        Assert.AreEqual(2, maxio.LookupCount);
    }

    private sealed class PendingEnrollmentHandler : HttpMessageHandler
    {
        public string? CustomerReference { get; set; }
        public int LookupCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.IsNotNull(request.RequestUri);
            Assert.AreEqual("http://billing.example.invalid/override/subscriptions/lookup.json", request.RequestUri.GetLeftPart(UriPartial.Path));
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            const string prefix = "?reference=";
            Assert.IsTrue(request.RequestUri.Query.StartsWith(prefix, StringComparison.Ordinal));
            var reference = Uri.UnescapeDataString(request.RequestUri.Query[prefix.Length..]);
            var pending = ++LookupCount == 1;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    subscription = new
                    {
                        id = 42,
                        state = pending ? "pending" : "active",
                        currency = "USD",
                        product_price_in_cents = 1499,
                        next_assessment_at = pending ? (DateTimeOffset?)null : new DateTimeOffset(2027, 1, 15, 0, 0, 0, TimeSpan.Zero),
                        reference,
                        customer = new { id = 21, reference = CustomerReference },
                        product = new { handle = "fixture-plan", name = "Fixture Plan", interval = 1, interval_unit = "month" }
                    }
                })
            });
        }
    }
}
