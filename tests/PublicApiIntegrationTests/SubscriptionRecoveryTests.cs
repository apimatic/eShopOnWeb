using System;
using System.Net;
using System.Net.Http;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionRecoveryTests
{
    [TestMethod]
    public async Task IssuedTokenAuthenticatesSubscriptionEndpoint()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        using var response = await client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("[]", await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task AnonymousCallsAreRejected()
    {
        using var response = await ProgramTest.NewClient.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task LostWriteResponsesAreReconciledWithoutSendingEitherWriteTwice()
    {
        var handler = new LostResponseHandler();
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://billing.invalid";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var dbOptions = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new CatalogContext(dbOptions);
        var service = new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db, NullLogger<SubscriptionService>.Instance);
        var user = new ApplicationUser { Id = "user-1", Email = "shopper@example.test" };

        var first = await service.Subscribe(user, "plan");
        var second = await service.Subscribe(user, "plan");
        var subscriptionClaim = await db.BillingClaims.SingleAsync(x => x.Id.StartsWith("subscription:"));
        db.BillingClaims.Remove(subscriptionClaim);
        await db.SaveChangesAsync();
        var recovered = await service.Subscribe(user, "plan");

        Assert.AreEqual(42, first?.Id);
        Assert.AreEqual(first?.Id, second?.Id);
        Assert.AreEqual(first?.Id, recovered?.Id);
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(1, handler.SubscriptionPosts);
    }

    private sealed class LostResponseHandler : HttpMessageHandler
    {
        public int CustomerPosts { get; private set; }
        public int SubscriptionPosts { get; private set; }
        private bool _customerCreated;
        private string? _subscriptionReference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/product_families/"))
                return Json(HttpStatusCode.OK, "[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":100}}]");
            if (path.EndsWith("/customers/lookup.json"))
                return _customerCreated ? Json(HttpStatusCode.OK, "{\"customer\":{\"id\":17}}") : Json(HttpStatusCode.NotFound, "{}");
            if (path.EndsWith("/customers.json") && request.Method == HttpMethod.Post)
            {
                CustomerPosts++;
                _customerCreated = true;
                throw new HttpRequestException("Response lost after customer creation");
            }
            if (path.EndsWith("/customers/17/subscriptions.json"))
                return Json(HttpStatusCode.OK, _subscriptionReference == null ? "[]" :
                    "[{\"subscription\":{\"id\":42,\"reference\":\"" + _subscriptionReference + "\",\"state\":\"active\",\"product\":{\"handle\":\"plan\"}}}]");
            if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
            {
                SubscriptionPosts++;
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var json = JsonDocument.Parse(body);
                _subscriptionReference = json.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                throw new HttpRequestException("Response lost after subscription creation");
            }
            throw new InvalidOperationException("Unexpected request: " + request.Method + " " + path);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }
}
