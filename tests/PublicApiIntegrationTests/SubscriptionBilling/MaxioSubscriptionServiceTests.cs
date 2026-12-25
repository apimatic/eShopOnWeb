using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionBilling;

[TestClass]
public sealed class MaxioSubscriptionServiceTests
{
    [TestMethod]
    public async Task RepeatedSubscribeReconcilesLostCreateResponsesWithoutDuplicateWrites()
    {
        var handler = new MaxioStubHandler(loseCreateResponses: true);
        using var fixture = await TestFixture.CreateAsync(handler);
        var principal = fixture.CreatePrincipal();
        var request = new SubscribeToPlanRequest
        {
            PlanHandle = "eshop-pro",
            FirstName = "Demo",
            LastName = "Shopper"
        };

        var first = await fixture.Service.SubscribeAsync(principal, request, CancellationToken.None);
        var second = await fixture.Service.SubscribeAsync(principal, request, CancellationToken.None);

        Assert.IsNotNull(first.Subscription);
        Assert.IsNotNull(second.Subscription);
        Assert.AreEqual(501, second.Subscription!.Id);
        Assert.AreEqual("active", second.Subscription.State);
        Assert.AreEqual("eshop-pro", second.Subscription.PlanHandle);
        Assert.AreEqual(29900L, second.Subscription.PriceInCents);
        Assert.AreEqual(299m, second.Subscription.Price);
        Assert.AreEqual(fixture.User.Id, handler.CustomerReference);
        Assert.AreEqual("eshop-pro", handler.SubscriptionProductHandle);
        Assert.AreEqual("invoice", handler.SubscriptionPaymentCollectionMethod);
        Assert.IsFalse(string.IsNullOrWhiteSpace(handler.SubscriptionReference));
        Assert.AreEqual(handler.SubscriptionReference, second.Subscription.Reference);
        Assert.AreEqual(1, handler.CustomerCreateCount);
        Assert.AreEqual(1, handler.SubscriptionCreateCount);
    }

    [TestMethod]
    public async Task SubscribeRejectsAPlanOutsideTheConfiguredFamilyBeforeWriting()
    {
        var handler = new MaxioStubHandler(loseCreateResponses: false);
        using var fixture = await TestFixture.CreateAsync(handler);

        var exception = await Assert.ThrowsExceptionAsync<MaxioBillingException>(() =>
            fixture.Service.SubscribeAsync(
                fixture.CreatePrincipal(),
                new SubscribeToPlanRequest
                {
                    PlanHandle = "not-in-the-family",
                    FirstName = "Demo",
                    LastName = "Shopper"
                },
                CancellationToken.None));

        Assert.AreEqual("plan_not_available", exception.Code);
        Assert.AreEqual(0, handler.CustomerCreateCount);
        Assert.AreEqual(0, handler.SubscriptionCreateCount);
    }

    private sealed class TestFixture : IDisposable
    {
        private readonly ServiceProvider _root;
        private readonly IServiceScope _scope;

        private TestFixture(
            ServiceProvider root,
            IServiceScope scope,
            MaxioSubscriptionService service,
            ApplicationUser user)
        {
            _root = root;
            _scope = scope;
            Service = service;
            User = user;
        }

        public MaxioSubscriptionService Service { get; }
        public ApplicationUser User { get; }

        public ClaimsPrincipal CreatePrincipal() => new(
            new ClaimsIdentity([new Claim(ClaimTypes.Name, User.UserName!)], "test"));

        public static async Task<TestFixture> CreateAsync(MaxioStubHandler handler)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppIdentityDbContext>(options =>
                options.UseInMemoryDatabase($"maxio-subscriptions-{Guid.NewGuid():N}"));
            services.AddIdentityCore<ApplicationUser>()
                .AddEntityFrameworkStores<AppIdentityDbContext>();

            var root = services.BuildServiceProvider();
            var scope = root.CreateScope();
            var scopedServices = scope.ServiceProvider;
            var identityDb = scopedServices.GetRequiredService<AppIdentityDbContext>();
            await identityDb.Database.EnsureCreatedAsync();

            var userManager = scopedServices.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                UserName = "subscriber@example.test",
                Email = "subscriber@example.test"
            };
            var createUser = await userManager.CreateAsync(user);
            if (!createUser.Succeeded)
            {
                scope.Dispose();
                root.Dispose();
                throw new InvalidOperationException("The subscription test user could not be created.");
            }

            var sdkOptions = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
                Timeout = TimeSpan.FromSeconds(2),
                Retry = new RetryOptions { MaxRetries = 0 },
                Logging = new LoggingOptions
                {
                    LoggerFactory = NullLoggerFactory.Instance,
                    LogRequestBody = false
                }
            };
            sdkOptions.Server.Production.Us.BaseUrl = "https://maxio.test";
            var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var maxio = new MaxioAdvancedBillingClient(httpClient, sdkOptions);
            var billingOptions = Options.Create(new MaxioBillingOptions
            {
                ApiKey = "test-key",
                Subdomain = "test-site",
                ProductFamilyHandle = "eshop-subscribe"
            });
            var service = new MaxioSubscriptionService(
                maxio,
                identityDb,
                userManager,
                billingOptions,
                scopedServices.GetRequiredService<ILogger<MaxioSubscriptionService>>());

            return new TestFixture(root, scope, service, user);
        }

        public void Dispose()
        {
            _scope.Dispose();
            _root.Dispose();
        }
    }

    private sealed class MaxioStubHandler : HttpMessageHandler
    {
        private const string FamilyResponse = """[{"product_family":{"id":101,"handle":"eshop-subscribe"}}]""";
        private const string ProductResponse = """[{"product":{"id":201,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}}]""";

        private readonly bool _loseCreateResponses;
        private int _customerCreateCount;
        private int _subscriptionCreateCount;
        private bool _customerExists;
        private bool _subscriptionExists;
        private string? _customerReference;
        private string? _subscriptionReference;
        private string? _subscriptionProductHandle;
        private string? _subscriptionPaymentCollectionMethod;

        public MaxioStubHandler(bool loseCreateResponses)
        {
            _loseCreateResponses = loseCreateResponses;
        }

        public int CustomerCreateCount => Volatile.Read(ref _customerCreateCount);
        public int SubscriptionCreateCount => Volatile.Read(ref _subscriptionCreateCount);
        public string? CustomerReference => _customerReference;
        public string? SubscriptionReference => _subscriptionReference;
        public string? SubscriptionProductHandle => _subscriptionProductHandle;
        public string? SubscriptionPaymentCollectionMethod => _subscriptionPaymentCollectionMethod;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            if (path.EndsWith("/product_families.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, FamilyResponse);
            }

            if (path.Contains("/product_families/", StringComparison.Ordinal) &&
                path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductResponse);
            }

            if (path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                return _customerExists
                    ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { customer = new { id = 301, reference = _customerReference } }))
                    : Json(HttpStatusCode.NotFound, "{}");
            }

            if (path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                return _subscriptionExists
                    ? Subscription(HttpStatusCode.OK)
                    : Json(HttpStatusCode.NotFound, "{}");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _customerCreateCount);
                using var customerDocument = JsonDocument.Parse(body!);
                _customerReference = customerDocument.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                _customerExists = true;
                if (_loseCreateResponses)
                {
                    throw new HttpRequestException("Simulated connection loss after provider processing.");
                }

                return Json(HttpStatusCode.Created, JsonSerializer.Serialize(new { customer = new { id = 301, reference = _customerReference } }));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _subscriptionCreateCount);
                using var subscriptionDocument = JsonDocument.Parse(body!);
                var subscription = subscriptionDocument.RootElement.GetProperty("subscription");
                _subscriptionReference = subscription.GetProperty("reference").GetString();
                _subscriptionProductHandle = subscription.GetProperty("product_handle").GetString();
                _subscriptionPaymentCollectionMethod = subscription.GetProperty("payment_collection_method").GetString();
                _subscriptionExists = true;
                if (_loseCreateResponses)
                {
                    throw new HttpRequestException("Simulated connection loss after provider processing.");
                }

                return Subscription(HttpStatusCode.Created);
            }

            throw new InvalidOperationException($"Unexpected Maxio stub request: {request.Method} {path}; body present: {body is not null}.");
        }

        private HttpResponseMessage Subscription(HttpStatusCode status) => Json(status,
            JsonSerializer.Serialize(new
            {
                subscription = new
                {
                    id = 501,
                    reference = _subscriptionReference,
                    state = "active",
                    product_price_in_cents = 29900,
                    currency = "USD",
                    next_assessment_at = "2027-01-25T00:00:00Z",
                    product = new { handle = _subscriptionProductHandle ?? "eshop-pro", name = "Pro Plan" }
                }
            }));

        private static HttpResponseMessage Json(HttpStatusCode status, string content) => new(status)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }
}
