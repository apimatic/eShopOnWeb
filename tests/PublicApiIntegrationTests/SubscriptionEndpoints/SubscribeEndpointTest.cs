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
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest
{
    [TestMethod]
    public async Task ReplayWaitsForPendingSignupToFinish()
    {
        var maxio = new PendingSignupHandler();
        using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-credential",
                    ["Maxio:ProductFamilyHandle"] = "test-family",
                    ["Maxio:Subdomain"] = "invalid subdomain",
                    ["Maxio:BaseUrl"] = "https://billing.example.test/prefix"
                }));
            host.ConfigureTestServices(services =>
                services.AddSingleton<IHttpMessageHandlerBuilderFilter>(new MaxioHandlerFilter(maxio)));
        });

        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var shopper = await users.FindByNameAsync("demouser@microsoft.com");
        maxio.CustomerReference = $"eshop-user-{shopper!.Id}";
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await ApiTokenHelper.GetNormalUserTokenAsync(client));

        using var response = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest { PlanHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var subscription = await response.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(42L, subscription!.Id);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(PendingSignupHandler.NextBillingDate, subscription.NextBillingDate);
        Assert.AreEqual(2, maxio.Lookups);
    }

    private sealed class MaxioHandlerFilter(PendingSignupHandler handler) : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            if (builder.Name == "MaxioClient")
            {
                builder.PrimaryHandler = handler;
            }
        };
    }

    private sealed class PendingSignupHandler : HttpMessageHandler
    {
        public static readonly DateTimeOffset NextBillingDate = new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);
        public string? CustomerReference { get; set; }
        public int Lookups { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual("billing.example.test", request.RequestUri!.Host);
            Assert.AreEqual("/prefix/subscriptions/lookup.json", request.RequestUri.AbsolutePath);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);

            Lookups++;
            var pending = Lookups == 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    subscription = new
                    {
                        id = 42,
                        state = pending ? "pending" : "active",
                        product_price_in_cents = 1000,
                        currency = "USD",
                        next_assessment_at = pending ? (DateTimeOffset?)null : NextBillingDate,
                        customer = new { id = 1, reference = CustomerReference },
                        product = new { handle = "plan", name = "Test Plan", interval = 1, interval_unit = "month" }
                    }
                })
            });
        }
    }
}
