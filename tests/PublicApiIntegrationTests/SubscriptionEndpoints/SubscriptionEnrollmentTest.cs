using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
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
    public async Task ConcurrentAndAmbiguousEnrollmentOnlyWritesOnce()
    {
        using var provider = new BillingTransport();
        using var application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = "stub-credential",
                    ["Maxio:Subdomain"] = "unused-subdomain",
                    ["Maxio:ProductFamilyHandle"] = "stub-family",
                    ["Maxio:BaseUrl"] = "https://billing.test/gateway"
                }));
            builder.ConfigureServices(services => services
                .AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => provider));
        });
        using var browser = application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false
        });

        using var anonymous = await browser.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var login = await browser.PostAsJsonAsync("/api/authenticate", new
        {
            username = "demouser@microsoft.com",
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        login.EnsureSuccessStatusCode();
        var credentials = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(credentials?.Result);
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credentials!.Token);

        using var unavailable = await browser.PostAsJsonAsync("/api/subscriptions",
            new SubscribeRequest { PlanHandle = "unavailable" });
        Assert.AreEqual(HttpStatusCode.NotFound, unavailable.StatusCode);
        Assert.AreEqual(0, provider.CustomerCreates);

        var request = new SubscribeRequest { PlanHandle = "available" };
        var firstWrite = browser.PostAsJsonAsync("/api/subscriptions", request);
        try
        {
            await provider.SubscriptionWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var concurrent = await browser.PostAsJsonAsync("/api/subscriptions", request);
            Assert.AreEqual(HttpStatusCode.Conflict, concurrent.StatusCode);
        }
        finally
        {
            provider.LoseResponse.TrySetResult();
        }

        using var ambiguous = await firstWrite;
        Assert.AreEqual(HttpStatusCode.Conflict, ambiguous.StatusCode);
        using var retryWhileUnknown = await browser.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.Conflict, retryWhileUnknown.StatusCode);

        provider.ShowCommittedSubscription = true;
        using var replay = await browser.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var subscription = await replay.Content.ReadFromJsonAsync<ShopperSubscription>();
        Assert.AreEqual(42, subscription?.Id);
        Assert.AreEqual(2900L, subscription?.PriceInCents);
        Assert.AreEqual("active", subscription?.State);

        var account = await browser.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(1, account?.Subscriptions.Count);
        Assert.AreEqual(subscription, account?.Subscriptions[0]);
        Assert.AreEqual(1, provider.CustomerCreates);
        Assert.AreEqual(1, provider.SubscriptionCreates);

        using var scope = application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        Assert.AreEqual(2, await database.BillingReservations.CountAsync(row => row.ProviderId.HasValue));
    }

    private sealed class BillingTransport : HttpMessageHandler
    {
        private int _customerCreates;
        private int _subscriptionCreates;
        private string? _customerReference;
        private string? _subscriptionReference;

        public int CustomerCreates => _customerCreates;
        public int SubscriptionCreates => _subscriptionCreates;
        public bool ShowCommittedSubscription { get; set; }
        public TaskCompletionSource SubscriptionWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LoseResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("billing.test", request.RequestUri!.Host);
            var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);

            switch (request.Method.Method, path)
            {
                case ("GET", "/gateway/product_families/handle:stub-family/products.json"):
                    return Reply(HttpStatusCode.OK, new[] { new { product = Product() } });
                case ("GET", "/gateway/customers/lookup.json"):
                    return _customerReference is not null && query["reference"] == _customerReference
                        ? Reply(HttpStatusCode.OK, new { customer = Customer() })
                        : Reply(HttpStatusCode.NotFound, new { });
                case ("POST", "/gateway/customers.json"):
                    Interlocked.Increment(ref _customerCreates);
                    using (var body = await ReadBodyAsync(request, ct))
                        _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                    return Reply(HttpStatusCode.Created, new { customer = Customer() });
                case ("GET", "/gateway/subscriptions/lookup.json"):
                    return ShowCommittedSubscription && query["reference"] == _subscriptionReference
                        ? Reply(HttpStatusCode.OK, SubscriptionResponse())
                        : Reply(HttpStatusCode.NotFound, new { });
                case ("POST", "/gateway/subscriptions.json"):
                    Interlocked.Increment(ref _subscriptionCreates);
                    using (var body = await ReadBodyAsync(request, ct))
                    {
                        var subscription = body.RootElement.GetProperty("subscription");
                        Assert.AreEqual("available", subscription.GetProperty("product_handle").GetString());
                        Assert.AreEqual(7, subscription.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        _subscriptionReference = subscription.GetProperty("reference").GetString();
                    }
                    SubscriptionWriteStarted.TrySetResult();
                    await LoseResponse.Task.WaitAsync(ct);
                    throw new HttpRequestException("The provider committed the subscription and the connection closed.");
                case ("GET", "/gateway/customers/7/subscriptions.json"):
                    return Reply(HttpStatusCode.OK, new[] { SubscriptionResponse() });
                default:
                    Assert.Fail($"Unexpected billing request {request.Method} {path}.");
                    return Reply(HttpStatusCode.InternalServerError, new { });
            }
        }

        private object Customer() => new { id = 7, reference = _customerReference };

        private static object Product() => new
        {
            handle = "available",
            name = "Available Plan",
            price_in_cents = 2900,
            interval = 1,
            interval_unit = "month",
            require_credit_card = false
        };

        private object SubscriptionResponse() => new
        {
            subscription = new
            {
                id = 42,
                reference = _subscriptionReference,
                customer = Customer(),
                product = Product(),
                product_price_in_cents = 2900,
                currency = "USD",
                state = "active",
                next_assessment_at = "2030-01-01T00:00:00Z"
            }
        };

        private static async Task<JsonDocument> ReadBodyAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            return JsonDocument.Parse(body);
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, object body) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
