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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Maxio;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    [TestMethod]
    public async Task Subscribe_reconciles_unknown_writes_and_replay_returns_same_subscription()
    {
        using var scenario = await Scenario.CreateAsync(failAfterRecordingWrites: true);
        var key = Guid.NewGuid();

        var created = await scenario.Service.SubscribeAsync(scenario.User.UserName!, "eshop-pro", key, CancellationToken.None);
        var replayed = await scenario.Service.SubscribeAsync(scenario.User.UserName!, "eshop-pro", key, CancellationToken.None);
        var mySubscriptions = await scenario.Service.GetMySubscriptionsAsync(scenario.User.UserName!, CancellationToken.None);

        Assert.AreEqual(41001, created.SubscriptionId);
        Assert.AreEqual("eshop-pro", created.PlanHandle);
        Assert.AreEqual(29900L, created.PriceInCents);
        Assert.AreEqual("USD", created.Currency);
        Assert.AreEqual("active", created.State);
        Assert.IsNotNull(created.NextBillingDate);
        Assert.AreEqual(created.SubscriptionId, replayed.SubscriptionId);
        Assert.AreEqual(1, scenario.Handler.CustomerCreateCount);
        Assert.AreEqual(1, scenario.Handler.SubscriptionCreateCount);
        Assert.AreEqual("invoice", scenario.Handler.LastPaymentCollectionMethod);
        Assert.AreEqual(1, mySubscriptions.Subscriptions.Count);
        Assert.AreEqual(created.SubscriptionId, mySubscriptions.Subscriptions[0].SubscriptionId);
    }

    [TestMethod]
    public async Task Reusing_idempotency_key_for_another_plan_is_rejected_before_a_second_write()
    {
        using var scenario = await Scenario.CreateAsync(failAfterRecordingWrites: false);
        var key = Guid.NewGuid();

        await scenario.Service.SubscribeAsync(scenario.User.UserName!, "eshop-pro", key, CancellationToken.None);
        var exception = await Assert.ThrowsExceptionAsync<MaxioIntegrationException>(() =>
            scenario.Service.SubscribeAsync(scenario.User.UserName!, "basic-plan", key, CancellationToken.None));

        Assert.AreEqual(409, exception.StatusCode);
        Assert.AreEqual(1, scenario.Handler.CustomerCreateCount);
        Assert.AreEqual(1, scenario.Handler.SubscriptionCreateCount);
    }

    private sealed class Scenario : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IServiceScope _scope;
        private readonly HttpClient _httpClient;

        public MaxioSubscriptionService Service { get; }
        public ApplicationUser User { get; }
        public StubMaxioHandler Handler { get; }

        private Scenario(
            ServiceProvider provider,
            IServiceScope scope,
            HttpClient httpClient,
            MaxioSubscriptionService service,
            ApplicationUser user,
            StubMaxioHandler handler)
        {
            _provider = provider;
            _scope = scope;
            _httpClient = httpClient;
            Service = service;
            User = user;
            Handler = handler;
        }

        public static async Task<Scenario> CreateAsync(bool failAfterRecordingWrites)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppIdentityDbContext>(options =>
                options.UseInMemoryDatabase("MaxioSubscriptionTests-" + Guid.NewGuid().ToString("N")));
            services.AddIdentityCore<ApplicationUser>()
                .AddEntityFrameworkStores<AppIdentityDbContext>();

            var provider = services.BuildServiceProvider();
            var scope = provider.CreateScope();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                UserName = "subscriber@example.test",
                Email = "subscriber@example.test"
            };
            var createUser = await userManager.CreateAsync(user, "Pass@word1");
            if (!createUser.Succeeded)
            {
                throw new InvalidOperationException("Could not create the in-memory test user.");
            }

            var handler = new StubMaxioHandler(failAfterRecordingWrites);
            var guardedHandler = new MaxioWriteOnceHandler { InnerHandler = handler };
            var httpClient = new HttpClient(guardedHandler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
                Timeout = TimeSpan.FromSeconds(2),
                Retry = RetryOptions.Disabled(),
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };
            options.Server.Production.Us.BaseUrl = "https://mock.maxio";

            var client = new MaxioAdvancedBillingClient(httpClient, options);
            var service = new MaxioSubscriptionService(
                client,
                new MaxioSettings { ProductFamilyHandle = "test-family" },
                scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>(),
                userManager,
                NullLogger<MaxioSubscriptionService>.Instance);

            return new Scenario(provider, scope, httpClient, service, user, handler);
        }

        public void Dispose()
        {
            _httpClient.Dispose();
            _scope.Dispose();
            _provider.Dispose();
        }
    }

    private sealed class StubMaxioHandler : HttpMessageHandler
    {
        private readonly bool _failAfterRecordingWrites;
        private bool _customerFailureEmitted;
        private bool _subscriptionFailureEmitted;
        private string? _customerReference;
        private string? _subscriptionReference;
        private string? _subscriptionJson;

        public int CustomerCreateCount { get; private set; }
        public int SubscriptionCreateCount { get; private set; }
        public string? LastPaymentCollectionMethod { get; private set; }

        public StubMaxioHandler(bool failAfterRecordingWrites)
        {
            _failAfterRecordingWrites = failAfterRecordingWrites;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """
                    [
                      { "product": { "id": 1, "handle": "eshop-pro", "name": "Pro Plan", "price_in_cents": 29900, "interval": 1, "interval_unit": "month", "require_credit_card": false } },
                      { "product": { "id": 2, "handle": "basic-plan", "name": "Basic Plan", "price_in_cents": 2900, "interval": 1, "interval_unit": "month", "require_credit_card": false } }
                    ]
                    """);
            }

            if (request.Method == HttpMethod.Get && path == "/site.json")
            {
                return Json(HttpStatusCode.OK, """{ "site": { "relationship_invoicing_enabled": false } }""");
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                if (_subscriptionJson is null)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                return Json(HttpStatusCode.OK, "{\"subscription\":" + _subscriptionJson + "}");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var reference = QueryValue(request.RequestUri, "reference");
                if (!string.Equals(reference, _customerReference, StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                return CustomerResponse();
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                return _subscriptionJson is null
                    ? Json(HttpStatusCode.OK, "[]")
                    : Json(HttpStatusCode.OK, "[{\"subscription\":" + _subscriptionJson + "}]");
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                CustomerCreateCount++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                if (_failAfterRecordingWrites && !_customerFailureEmitted)
                {
                    _customerFailureEmitted = true;
                    throw new HttpRequestException("Simulated disconnect after recording the customer.");
                }

                return CustomerResponse();
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                SubscriptionCreateCount++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var subscription = body.RootElement.GetProperty("subscription");
                _subscriptionReference = subscription.GetProperty("reference").GetString();
                LastPaymentCollectionMethod = subscription.GetProperty("payment_collection_method").GetString();
                _subscriptionJson = BuildSubscription(_subscriptionReference!, subscription.GetProperty("product_handle").GetString()!);

                if (_failAfterRecordingWrites && !_subscriptionFailureEmitted)
                {
                    _subscriptionFailureEmitted = true;
                    throw new HttpRequestException("Simulated disconnect after recording the subscription.");
                }

                return Json(HttpStatusCode.Created, "{\"subscription\":" + _subscriptionJson + "}");
            }

            throw new InvalidOperationException($"Unexpected Maxio SDK call: {request.Method} {request.RequestUri.AbsolutePath}");
        }

        private HttpResponseMessage CustomerResponse() => Json(HttpStatusCode.OK, $$"""
            { "customer": { "id": 31001, "reference": {{JsonSerializer.Serialize(_customerReference)}}, "first_name": "Subscriber", "last_name": "Test", "email": "subscriber@example.test" } }
            """);

        private static string BuildSubscription(string reference, string planHandle) => JsonSerializer.Serialize(new
        {
            id = 41001,
            reference,
            state = "active",
            product = new
            {
                handle = planHandle,
                name = planHandle == "eshop-pro" ? "Pro Plan" : "Basic Plan",
                price_in_cents = planHandle == "eshop-pro" ? 29900 : 2900,
                interval = 1,
                interval_unit = "month"
            },
            product_price_in_cents = planHandle == "eshop-pro" ? 29900 : 2900,
            currency = "USD",
            next_assessment_at = "2027-01-25T00:00:00Z"
        });

        private static string QueryValue(Uri uri, string key)
        {
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 2 && string.Equals(parts[0], key, StringComparison.Ordinal))
                {
                    return Uri.UnescapeDataString(parts[1]);
                }
            }

            return string.Empty;
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string content) => new(status)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }
}
