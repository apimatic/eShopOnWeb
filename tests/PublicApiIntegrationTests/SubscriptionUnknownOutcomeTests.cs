using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public sealed class SubscriptionUnknownOutcomeTests
{
    [TestMethod]
    public async Task RepeatedSubscribeDoesNotCreateAgainAfterUnacknowledgedProviderWrite()
    {
        var customerCreateAttempts = 0;
        var subscriptionCreateAttempts = 0;
        var providerHasCustomer = false;
        var providerHasSubscription = false;
        using var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK,
                    "[{\"product\":{\"handle\":\"test-plan\",\"name\":\"Test plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            }

            if (path.Equals("/customers/lookup.json", StringComparison.Ordinal))
            {
                return providerHasCustomer
                    ? JsonResponse(HttpStatusCode.OK,
                        "{\"customer\":{\"id\":456,\"reference\":\"customer-ref\",\"first_name\":\"Shopper\",\"last_name\":\"Test\",\"email\":\"shopper@example.test\"}}")
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (path.Equals("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                return providerHasSubscription
                    ? JsonResponse(HttpStatusCode.OK,
                        "{\"subscription\":{\"id\":789,\"state\":\"active\",\"product_price_in_cents\":2900,\"current_period_ends_at\":\"2030-01-01T00:00:00Z\",\"next_assessment_at\":\"2030-01-01T00:00:00Z\",\"product\":{\"handle\":\"test-plan\",\"name\":\"Test plan\",\"interval\":1,\"interval_unit\":\"month\"}}}")
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (path.Equals("/customers.json", StringComparison.Ordinal) &&
                request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref customerCreateAttempts);
                // Simulate the provider accepting the write and dropping its response.
                providerHasCustomer = true;
                throw new HttpRequestException("Simulated customer response loss after create.");
            }

            if (path.Equals("/subscriptions.json", StringComparison.Ordinal) &&
                request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref subscriptionCreateAttempts);
                providerHasSubscription = true;
                throw new HttpRequestException("Simulated subscription response loss after create.");
            }

            throw new InvalidOperationException($"Unexpected SDK request: {request.Method} {path}");
        });

        var sdkOptions = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" }
        };
        sdkOptions.Server.Production.Us.Site = "test-site";
        sdkOptions.Server.Production.Us.BaseUrl = "https://maxio.invalid";
        using var httpClient = new HttpClient(handler);
        var client = new MaxioAdvancedBillingClient(httpClient, sdkOptions);

        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        using var db = new AppIdentityDbContext(dbOptions);
        var billing = new SubscriptionBillingService(
            client,
            db,
            Options.Create(new MaxioSettings
            {
                ApiKey = "test-key",
                Subdomain = "test-site",
                ProductFamilyHandle = "test-family"
            }),
            NullLogger<SubscriptionBillingService>.Instance);
        var user = new ApplicationUser { Id = "user-1", Email = "shopper@example.test" };

        var first = await billing.SubscribeAsync(user, "test-plan", CancellationToken.None);
        var repeated = await billing.SubscribeAsync(user, "test-plan", CancellationToken.None);

        Assert.IsFalse(first.IsPending);
        Assert.AreEqual(789, first.Subscription?.SubscriptionId);
        Assert.IsTrue(repeated.WasAlreadySubscribed);
        Assert.AreEqual(1, customerCreateAttempts, "The ambiguous customer POST must not be sent a second time.");
        Assert.AreEqual(1, subscriptionCreateAttempts, "The ambiguous subscription POST must not be sent a second time.");
        Assert.AreEqual(456, (await db.Set<MaxioCustomerLink>().SingleAsync()).MaxioCustomerId);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
