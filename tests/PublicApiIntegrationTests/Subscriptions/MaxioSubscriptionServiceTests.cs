using System;
using System.Collections.Generic;
using System.Linq;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public sealed class MaxioSubscriptionServiceTests
{
    private const string UserId = "stable-test-user-id";

    [TestMethod]
    public async Task RecoversAcceptedCustomerAndSubscriptionWritesWithoutDuplicatingThem()
    {
        var handler = new MaxioWriteRecoveryHandler(UserId);
        using var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var maxioClient = CreateClient(httpClient);

        var databaseName = "first-run-" + Guid.NewGuid().ToString("N");
        await using var dbContext = CreateContext(databaseName);
        await AddUserAsync(dbContext);
        var service = CreateService(maxioClient, dbContext);
        await using var concurrentContext = CreateContext(databaseName);
        var concurrentService = CreateService(maxioClient, concurrentContext);

        var results = await Task.WhenAll(
            service.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None),
            concurrentService.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None));
        var first = results.Single(result => result.Created);
        var second = results.Single(result => !result.Created);
        Assert.IsTrue(first.Created);
        Assert.IsFalse(second.Created);
        Assert.AreEqual("eshop-pro", first.Subscription.PlanHandle);
        Assert.AreEqual("active", first.Subscription.State);
        Assert.AreEqual(299m, first.Subscription.Price);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);

        await using var restartedContext = CreateContext("restarted-run-" + Guid.NewGuid().ToString("N"));
        await AddUserAsync(restartedContext);
        var restartedService = CreateService(maxioClient, restartedContext);
        var afterRestart = await restartedService.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None);

        Assert.IsFalse(afterRestart.Created);
        Assert.AreEqual(first.Subscription.Id, afterRestart.Subscription.Id);
        Assert.AreEqual(1, handler.CustomerCreatePosts);
        Assert.AreEqual(1, handler.SubscriptionCreatePosts);

        using var customerBody = JsonDocument.Parse(handler.CustomerCreateBody!);
        Assert.AreEqual(UserId, customerBody.RootElement.GetProperty("customer").GetProperty("reference").GetString());

        using var subscriptionBody = JsonDocument.Parse(handler.SubscriptionCreateBody!);
        var sentSubscription = subscriptionBody.RootElement.GetProperty("subscription");
        Assert.AreEqual("eshop-pro", sentSubscription.GetProperty("product_handle").GetString());
        Assert.AreEqual(42, sentSubscription.GetProperty("customer_id").GetInt32());
        Assert.AreEqual("invoice", sentSubscription.GetProperty("payment_collection_method").GetString());
        Assert.IsTrue(sentSubscription.GetProperty("reference").GetString()!.StartsWith("eshop-sub-", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task DoesNotRetryCustomerCreateWhileTheOutcomeIsUnknown()
    {
        var handler = new MaxioWriteRecoveryHandler(UserId, customerVisibleAfterWrite: false);
        using var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var maxioClient = CreateClient(httpClient);

        await using var dbContext = CreateContext("unknown-customer-" + Guid.NewGuid().ToString("N"));
        await AddUserAsync(dbContext);
        var service = CreateService(maxioClient, dbContext);

        await Assert.ThrowsExceptionAsync<SubscriptionOutcomePendingException>(
            () => service.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<SubscriptionOutcomePendingException>(
            () => service.SubscribeAsync(UserId, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(1, handler.CustomerCreatePosts);
        Assert.AreEqual(0, handler.SubscriptionCreatePosts);
        var claim = await dbContext.MaxioCustomerMappings.SingleAsync();
        Assert.AreEqual("Unknown", claim.Status);
        Assert.IsNull(claim.CustomerId);
    }

    private static AppIdentityDbContext CreateContext(string name)
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(name)
            .Options;
        return new AppIdentityDbContext(options);
    }

    private static async Task AddUserAsync(AppIdentityDbContext dbContext)
    {
        dbContext.Users.Add(new ApplicationUser
        {
            Id = UserId,
            UserName = "demo@example.test",
            NormalizedUserName = "DEMO@EXAMPLE.TEST",
            Email = "demo@example.test",
            NormalizedEmail = "DEMO@EXAMPLE.TEST"
        });
        await dbContext.SaveChangesAsync();
    }

    private static MaxioSubscriptionService CreateService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext dbContext) =>
        new(
            client,
            Microsoft.Extensions.Options.Options.Create(new MaxioSettings
            {
                ApiKey = "test-api-key",
                Subdomain = "sandbox-test",
                ProductFamilyHandle = "test-family"
            }),
            dbContext,
            new MaxioProvisioningLock(dbContext));

    private static MaxioAdvancedBillingClient CreateClient(HttpClient httpClient)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            Retry = RetryOptions.Disabled(),
            Timeout = TimeSpan.FromSeconds(5),
            BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        return new MaxioAdvancedBillingClient(httpClient, options);
    }

    private sealed class MaxioWriteRecoveryHandler(
        string userReference,
        bool customerVisibleAfterWrite = true) : HttpMessageHandler
    {
        private bool _customerExists;
        private string? _subscriptionJson;

        public int CustomerCreatePosts { get; private set; }
        public int SubscriptionCreatePosts { get; private set; }
        public string? CustomerCreateBody { get; private set; }
        public string? SubscriptionCreateBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            if (request.Method == HttpMethod.Get && path.Contains("/product_families/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK,
                    """[{"product":{"id":18,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}}]""");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                if (!_customerExists || QueryValue(request.RequestUri, "reference") != userReference)
                {
                    return Json(HttpStatusCode.NotFound, """{"errors":["not found"]}""");
                }

                return CustomerResponse();
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                CustomerCreatePosts++;
                CustomerCreateBody = body;
                _customerExists = customerVisibleAfterWrite;
                throw new HttpRequestException("The test provider accepted the customer write before the connection closed.");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/42/subscriptions.json")
            {
                var items = _subscriptionJson is null
                    ? "[]"
                    : "[" + _subscriptionJson + "]";
                return Json(HttpStatusCode.OK, items);
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                SubscriptionCreatePosts++;
                SubscriptionCreateBody = body;
                using var document = JsonDocument.Parse(body!);
                var subscription = document.RootElement.GetProperty("subscription");
                var reference = subscription.GetProperty("reference").GetString();
                _subscriptionJson = SubscriptionResponse(reference!);
                throw new HttpRequestException("The test provider accepted the subscription write before the connection closed.");
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                var reference = QueryValue(request.RequestUri, "reference");
                if (_subscriptionJson is null || !string.Equals(reference, SubscriptionReference(), StringComparison.Ordinal))
                {
                    return Json(HttpStatusCode.NotFound, """{"errors":["not found"]}""");
                }

                return Json(HttpStatusCode.OK, _subscriptionJson);
            }

            return Json(HttpStatusCode.NotFound, """{"errors":["unexpected test request"]}""");
        }

        private HttpResponseMessage CustomerResponse() => Json(HttpStatusCode.OK,
            "{\"customer\":{\"id\":42,\"first_name\":\"demo\",\"last_name\":\"Shopper\",\"email\":\"demo@example.test\",\"reference\":\"" + userReference + "\"}}");

        private string SubscriptionReference()
        {
            if (_subscriptionJson is null)
            {
                return string.Empty;
            }

            using var document = JsonDocument.Parse(_subscriptionJson);
            return document.RootElement.GetProperty("subscription").GetProperty("reference").GetString()!;
        }

        private static string SubscriptionResponse(string reference) =>
            "{\"subscription\":{\"id\":7001,\"state\":\"active\",\"product_price_in_cents\":29900,\"currency\":\"USD\",\"next_assessment_at\":\"2027-01-24T12:00:00Z\",\"reference\":\"" + reference + "\",\"customer\":{\"id\":42},\"product\":{\"id\":18,\"name\":\"Pro Plan\",\"handle\":\"eshop-pro\"}}}";

        private static string? QueryValue(Uri uri, string name)
        {
            foreach (var item in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = item.Split('=', 2);
                if (Uri.UnescapeDataString(pair[0]) == name)
                {
                    return pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : string.Empty;
                }
            }

            return null;
        }

        private static HttpResponseMessage Json(HttpStatusCode statusCode, string value) => new(statusCode)
        {
            Content = new StringContent(value, Encoding.UTF8, "application/json")
        };
    }
}
