using System;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public sealed class MaxioSubscriptionBillingServiceTests
{
    [TestMethod]
    public async Task CustomerCreateConnectionFailure_KeepsClaimAndPreventsAnotherCreate()
    {
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return ProductList();
            }

            if (path == "/customers/lookup.json" && request.Method == HttpMethod.Get)
            {
                return NotFound();
            }

            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                throw new HttpRequestException("simulated connection reset");
            }

            throw new InvalidOperationException("Unexpected Maxio request in the test stub.");
        });

        using var fixture = await TestFixture.CreateAsync(handler);
        var first = await fixture.SubscribeInNewScopeAsync("test-plan");
        var second = await fixture.SubscribeInNewScopeAsync("test-plan");

        Assert.AreEqual("pending", first.Status);
        Assert.AreEqual("pending", second.Status);
        Assert.AreEqual(1, handler.Requests.Count(request => request.Method == HttpMethod.Post &&
            request.Path == "/customers.json"));
        Assert.AreEqual(0, handler.Requests.Count(request => request.Path == "/subscriptions.json"));

        using var scope = fixture.Services.CreateScope();
        var claim = await scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>()
            .MaxioCustomerClaims.SingleAsync(item => item.UserId == fixture.UserId);
        Assert.IsNull(claim.CustomerId);
    }

    [TestMethod]
    public async Task SubscriptionCreateConnectionFailure_KeepsClaimAndPreventsAnotherCreate()
    {
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return ProductList();
            }

            if (path == "/customers/lookup.json" && request.Method == HttpMethod.Get)
            {
                return Json(HttpStatusCode.OK, """{"customer":{"id":41,"reference":"customer-ref","email":"shopper@example.test"}}""");
            }

            if (path == "/subscriptions/lookup.json" && request.Method == HttpMethod.Get)
            {
                return NotFound();
            }

            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                throw new HttpRequestException("simulated connection reset");
            }

            throw new InvalidOperationException("Unexpected Maxio request in the test stub.");
        });

        using var fixture = await TestFixture.CreateAsync(handler);
        var first = await fixture.SubscribeInNewScopeAsync("test-plan");
        var second = await fixture.SubscribeInNewScopeAsync("test-plan");

        Assert.AreEqual("pending", first.Status);
        Assert.AreEqual("pending", second.Status);
        Assert.AreEqual(1, handler.Requests.Count(request => request.Method == HttpMethod.Post &&
            request.Path == "/subscriptions.json"));

        using var scope = fixture.Services.CreateScope();
        var claim = await scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>()
            .MaxioSubscriptionClaims.SingleAsync(item =>
                item.UserId == fixture.UserId && item.ProductHandle == "test-plan");
        Assert.IsNull(claim.SubscriptionId);
    }

    [TestMethod]
    public async Task SubscriptionCreateTriesAnotherNoCardCollectionModeAfterDefiniteProviderRejection()
    {
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return ProductList();
            }

            if (path == "/customers/lookup.json" && request.Method == HttpMethod.Get)
            {
                return Json(HttpStatusCode.OK, """{"customer":{"id":41,"reference":"customer-ref","email":"shopper@example.test"}}""");
            }

            if (path == "/subscriptions/lookup.json" && request.Method == HttpMethod.Get)
            {
                return NotFound();
            }

            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                var method = body.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString();
                return method == "invoice"
                    ? Json(HttpStatusCode.UnprocessableEntity, """{"errors":["payment collection method"]}""")
                    : Json(HttpStatusCode.Created, """{"subscription":{"id":81,"reference":"subscription-ref","state":"active","product_price_in_cents":1000,"currency":"USD"}}""");
            }

            throw new InvalidOperationException("Unexpected Maxio request in the test stub.");
        });

        using var fixture = await TestFixture.CreateAsync(handler);
        var result = await fixture.SubscribeInNewScopeAsync("test-plan");

        Assert.AreEqual("created", result.Status);
        Assert.AreEqual(81, result.Subscription?.SubscriptionId);
        var attemptedMethods = handler.Requests
            .Where(request => request.Method == HttpMethod.Post && request.Path == "/subscriptions.json")
            .Select(request =>
            {
                using var body = JsonDocument.Parse(request.Body!);
                return body.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString();
            })
            .ToArray();
        CollectionAssert.AreEqual(new[] { "invoice", "remittance" }, attemptedMethods);
    }

    private static HttpResponseMessage ProductList() => Json(
        HttpStatusCode.OK,
        """[{"product":{"id":7,"name":"Test plan","handle":"test-plan","price_in_cents":1000,"interval":1,"interval_unit":"month"}}]""");

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string body) => new(statusCode)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public System.Collections.Generic.List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!.AbsolutePath, body));
            var response = respond(request);
            response.RequestMessage = request;
            return response;
        }
    }

    private sealed record RecordedRequest(HttpMethod Method, string Path, string? Body);

    private sealed class TestFixture : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly MaxioAdvancedBillingClient _client;

        private TestFixture(ServiceProvider services, string userId, HttpClient httpClient, MaxioAdvancedBillingClient client)
        {
            Services = services;
            UserId = userId;
            _httpClient = httpClient;
            _client = client;
        }

        public ServiceProvider Services { get; }

        public string UserId { get; }

        public static async Task<TestFixture> CreateAsync(RecordingHandler handler)
        {
            var services = new ServiceCollection();
            var databaseName = Guid.NewGuid().ToString("N");
            services.AddLogging();
            services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(databaseName));
            services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<AppIdentityDbContext>();
            var provider = services.BuildServiceProvider();

            string userId;
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
                await db.Database.EnsureCreatedAsync();
                var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = new ApplicationUser { UserName = "shopper@example.test", Email = "shopper@example.test" };
                var createResult = await userManager.CreateAsync(user, "TestPass1!");
                Assert.IsTrue(createResult.Succeeded, "The in-memory test user could not be created.");
                userId = user.Id;
            }

            var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var client = new MaxioAdvancedBillingClient(httpClient, new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
                Retry = new RetryOptions { MaxRetries = 0 },
                Timeout = TimeSpan.FromSeconds(1),
                Logging = new LoggingOptions
                {
                    LoggerFactory = NullLoggerFactory.Instance,
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            });

            return new TestFixture(provider, userId, httpClient, client);
        }

        public async Task<SubscriptionEnrollmentOutcome> SubscribeInNewScopeAsync(string planHandle)
        {
            using var scope = Services.CreateScope();
            var service = new MaxioSubscriptionBillingService(
                _client,
                scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>(),
                scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                Options.Create(new MaxioSettings { ProductFamilyHandle = "test-family" }),
                scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MaxioSubscriptionBillingService>>());

            return await service.SubscribeAsync(UserId, planHandle, CancellationToken.None);
        }

        public void Dispose()
        {
            _httpClient.Dispose();
            Services.Dispose();
        }
    }
}
