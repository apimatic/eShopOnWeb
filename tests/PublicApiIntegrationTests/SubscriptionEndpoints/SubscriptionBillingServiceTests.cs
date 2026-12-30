using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionBillingServiceTests
{
    [TestMethod]
    public async Task CustomerCreateConnectionFailure_ReconcilesByCustomerReferenceWithoutResending()
    {
        var (subscription, handler) = await SubscribeAsync(failCustomerCreateAfterProviderAcceptance: true);

        Assert.AreEqual(1001, subscription.SubscriptionId);
        Assert.AreEqual(1, handler.CustomerCreateCount);
        Assert.AreEqual(1, handler.SubscriptionCreateCount);
        Assert.AreEqual(1, handler.CustomerReferenceReadAfterCreateCount);
        Assert.AreEqual("invoice", handler.PaymentCollectionMethod);
        Assert.IsFalse(handler.SentPaymentCredentials);
    }

    [TestMethod]
    public async Task SubscriptionCreateConnectionFailure_ReconcilesBySubscriptionReferenceWithoutResending()
    {
        var (subscription, handler) = await SubscribeAsync(
            failSubscriptionCreateAfterProviderAcceptance: true,
            customerAlreadyExists: true);

        Assert.AreEqual(1001, subscription.SubscriptionId);
        Assert.AreEqual(0, handler.CustomerCreateCount);
        Assert.AreEqual(1, handler.SubscriptionCreateCount);
        Assert.AreEqual(1, handler.SubscriptionReferenceReadAfterCreateCount);
        Assert.AreEqual("invoice", handler.PaymentCollectionMethod);
        Assert.IsFalse(handler.SentPaymentCredentials);
    }

    private static async Task<(MySubscriptionDto Subscription, StubMaxioHandler Handler)> SubscribeAsync(
        bool failCustomerCreateAfterProviderAcceptance = false,
        bool failSubscriptionCreateAfterProviderAcceptance = false,
        bool customerAlreadyExists = false)
    {
        var handler = new StubMaxioHandler(
            failCustomerCreateAfterProviderAcceptance,
            failSubscriptionCreateAfterProviderAcceptance,
            customerAlreadyExists);
        using var httpClient = new HttpClient(handler);
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = "unit-test-key", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 2 }
        };
        options.Server.Production.Us.Site = "unit-test";
        var maxioClient = new MaxioAdvancedBillingClient(httpClient, options);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppIdentityDbContext>(database =>
            database.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AppIdentityDbContext>();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser
        {
            UserName = "subscriber@example.test",
            Email = "subscriber@example.test"
        };
        var userCreate = await userManager.CreateAsync(user);
        Assert.IsTrue(userCreate.Succeeded);

        var billing = new SubscriptionBillingService(
            maxioClient,
            context,
            userManager,
            Options.Create(new MaxioBillingSettings
            {
                ApiKey = "unit-test-key",
                Subdomain = "unit-test",
                ProductFamilyHandle = "unit-test-family"
            }),
            NullLogger<SubscriptionBillingService>.Instance);

        var subscription = await billing.SubscribeAsync(user.Id, "basic-plan", CancellationToken.None);
        return (subscription, handler);
    }

    private sealed class StubMaxioHandler : HttpMessageHandler
    {
        private const string CustomerJson = """
            {"customer":{"id":701,"reference":"eshop-user-test"}}
            """;
        private const string SubscriptionJson = """
            {"subscription":{"id":1001,"state":"active","product_price_in_cents":2900,"next_assessment_at":"2027-01-31T00:00:00Z","currency":"USD","product":{"handle":"basic-plan","name":"Basic Plan"}}}
            """;

        private readonly bool _failCustomerCreateAfterProviderAcceptance;
        private readonly bool _failSubscriptionCreateAfterProviderAcceptance;
        private bool _customerExists;
        private bool _subscriptionExists;

        public int CustomerCreateCount { get; private set; }
        public int SubscriptionCreateCount { get; private set; }
        public int CustomerReferenceReadAfterCreateCount { get; private set; }
        public int SubscriptionReferenceReadAfterCreateCount { get; private set; }
        public string? PaymentCollectionMethod { get; private set; }
        public bool SentPaymentCredentials { get; private set; }

        public StubMaxioHandler(
            bool failCustomerCreateAfterProviderAcceptance,
            bool failSubscriptionCreateAfterProviderAcceptance,
            bool customerAlreadyExists)
        {
            _failCustomerCreateAfterProviderAcceptance = failCustomerCreateAfterProviderAcceptance;
            _failSubscriptionCreateAfterProviderAcceptance = failSubscriptionCreateAfterProviderAcceptance;
            _customerExists = customerAlreadyExists;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Get && path.Contains("/product_families/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """
                    [{"product":{"id":21,"name":"Basic Plan","handle":"basic-plan","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]
                    """);
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                if (!_customerExists)
                {
                    return Json(HttpStatusCode.NotFound, "{}");
                }

                if (CustomerCreateCount > 0)
                {
                    CustomerReferenceReadAfterCreateCount++;
                }

                return Json(HttpStatusCode.OK, CustomerJson);
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                CustomerCreateCount++;
                _customerExists = true;
                if (_failCustomerCreateAfterProviderAcceptance)
                {
                    throw new HttpRequestException("Simulated connection reset after provider acceptance.");
                }

                return Json(HttpStatusCode.Created, CustomerJson);
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                if (!_subscriptionExists)
                {
                    return Json(HttpStatusCode.NotFound, "{}");
                }

                SubscriptionReferenceReadAfterCreateCount++;
                return Json(HttpStatusCode.OK, SubscriptionJson);
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                SubscriptionCreateCount++;
                using (var requestBody = JsonDocument.Parse(
                           await request.Content!.ReadAsStringAsync(cancellationToken)))
                {
                    var subscription = requestBody.RootElement.GetProperty("subscription");
                    PaymentCollectionMethod = subscription.GetProperty("payment_collection_method").GetString();
                    SentPaymentCredentials = subscription.TryGetProperty("payment_profile_attributes", out _) ||
                                             subscription.TryGetProperty("credit_card_attributes", out _) ||
                                             subscription.TryGetProperty("bank_account_attributes", out _);
                }

                _subscriptionExists = true;
                if (_failSubscriptionCreateAfterProviderAcceptance)
                {
                    throw new HttpRequestException("Simulated connection reset after provider acceptance.");
                }

                return Json(HttpStatusCode.Created, SubscriptionJson);
            }

            await Task.CompletedTask;
            return Json(HttpStatusCode.NotFound, "{}");
        }

        private static HttpResponseMessage Json(HttpStatusCode statusCode, string body) => new(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }
}
