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
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscription;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionBillingServiceTests
{
    private const string UserName = "demouser@microsoft.com";
    private const string CustomerReference = "eshop-user:demouser@microsoft.com";
    private const string SubscriptionReference = "eshop-sub:demouser@microsoft.com";

    [TestMethod]
    public async Task ListPlans_returns_non_archived_plans()
    {
        var handler = new StubHandler((request, _) =>
        {
            Assert.IsTrue(request.RequestUri!.AbsolutePath.Contains("products.json"));
            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new object[]
            {
                new
                {
                    product = new
                    {
                        id = 1,
                        handle = "eshop-pro",
                        name = "Pro Plan",
                        price_in_cents = 29900,
                        interval = 1,
                        interval_unit = "month",
                        require_credit_card = false,
                        taxable = false
                    }
                },
                new
                {
                    product = new
                    {
                        id = 2,
                        handle = "archived-plan",
                        name = "Archived Plan",
                        price_in_cents = 100,
                        archived_at = "2026-01-01T00:00:00Z"
                    }
                }
            }));
        });

        var (provider, userManager) = await CreateUserManagerAsync();
        using (provider)
        using (var catalogContext = CreateCatalogContext())
        {
            var service = CreateService(handler, catalogContext, userManager);
            var result = await service.ListPlansAsync(Guid.NewGuid(), CancellationToken.None);

            Assert.AreEqual(1, result.Plans.Count);
            Assert.AreEqual("eshop-pro", result.Plans[0].Handle);
            Assert.AreEqual("Pro Plan", result.Plans[0].Name);
            Assert.AreEqual(29900, result.Plans[0].PriceInCents);
            Assert.AreEqual(299m, result.Plans[0].Price);
            Assert.IsFalse(result.IsTruncated);
        }
    }

    [TestMethod]
    public async Task ListPlans_marks_result_truncated_at_page_cap()
    {
        var productsJson = JsonSerializer.Serialize(Enumerable.Range(0, 200).Select(i => new
        {
            product = new
            {
                id = i + 1,
                handle = $"plan-{i}",
                name = $"Plan {i}",
                price_in_cents = 100,
                interval = 1,
                interval_unit = "month"
            }
        }).ToArray());

        var handler = new StubHandler((_, _) => Json(HttpStatusCode.OK, productsJson));
        var (provider, userManager) = await CreateUserManagerAsync();
        using (provider)
        using (var catalogContext = CreateCatalogContext())
        {
            var service = CreateService(handler, catalogContext, userManager);
            var result = await service.ListPlansAsync(Guid.NewGuid(), CancellationToken.None);

            Assert.IsTrue(result.IsTruncated);
            Assert.AreEqual(10, handler.Requests.Count);
            Assert.AreEqual(2000, result.Plans.Count);
        }
    }

    [TestMethod]
    public async Task Subscribe_creates_customer_and_subscription_once_and_is_idempotent()
    {
        var state = new StubState();
        var handler = CreateStandardHandler(state);
        var (provider, userManager) = await CreateUserManagerAsync();

        var databaseName = $"catalog-{Guid.NewGuid()}";
        SubscribeResult first;
        SubscribeResult second;

        using (provider)
        {
            using (var firstContext = CreateCatalogContext(databaseName))
            {
                var firstService = CreateService(handler, firstContext, userManager);
                first = await firstService.SubscribeAsync(UserName, "eshop-pro", Guid.NewGuid(), CancellationToken.None);
            }

            using (var secondContext = CreateCatalogContext(databaseName))
            {
                var secondService = CreateService(handler, secondContext, userManager);
                second = await secondService.SubscribeAsync(UserName, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

                var customerLink = secondContext.MaxioCustomerLinks.Single();
                Assert.AreEqual(CustomerReference, customerLink.Reference);
                Assert.AreEqual(555, customerLink.MaxioCustomerId);
                Assert.AreEqual(MaxioClaimStatus.Completed, customerLink.Status);

                var subscriptionClaim = secondContext.MaxioSubscriptionClaims.Single();
                Assert.AreEqual(SubscriptionReference, subscriptionClaim.Reference);
                Assert.AreEqual(777, subscriptionClaim.MaxioSubscriptionId);
                Assert.AreEqual(MaxioClaimStatus.Completed, subscriptionClaim.Status);
            }
        }

        Assert.IsTrue(first.Created);
        Assert.IsFalse(second.Created);
        Assert.AreEqual(777, first.Subscription.Id);
        Assert.AreEqual(777, second.Subscription.Id);
        Assert.AreEqual("eshop-pro", first.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", first.Subscription.PlanName);
        Assert.AreEqual(29900, first.Subscription.PriceInCents);
        Assert.AreEqual(299m, first.Subscription.Price);
        Assert.AreEqual("active", first.Subscription.State);
        Assert.IsNotNull(first.Subscription.NextBillingDate);
        Assert.AreEqual(555, first.Subscription.CustomerId);
        Assert.AreEqual(1, state.CustomerPosts);
        Assert.AreEqual(1, state.SubscriptionPosts);

        var customerBody = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Path.Contains("customers.json")).Body!;
        StringAssert.Contains(customerBody, $"\"reference\":\"{CustomerReference}\"");
        StringAssert.Contains(customerBody, $"\"email\":\"{UserName}\"");

        var subscriptionBody = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Path.Contains("subscriptions.json")).Body!;
        StringAssert.Contains(subscriptionBody, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(subscriptionBody, "\"customer_id\":555");
        StringAssert.Contains(subscriptionBody, $"\"reference\":\"{SubscriptionReference}\"");
        StringAssert.Contains(subscriptionBody, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task Subscribe_reconciles_ambiguous_customer_write_by_finding_customer()
    {
        var state = new StubState { ThrowOnCustomerCreate = true };
        var handler = CreateStandardHandler(state);
        var (provider, userManager) = await CreateUserManagerAsync();

        using (provider)
        using (var catalogContext = CreateCatalogContext())
        {
            var service = CreateService(handler, catalogContext, userManager);
            var result = await service.SubscribeAsync(UserName, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

            Assert.IsTrue(result.Created);
            Assert.AreEqual(777, result.Subscription.Id);
            Assert.AreEqual(555, result.Subscription.CustomerId);
            Assert.AreEqual(1, state.CustomerPosts);
            Assert.AreEqual(2, state.CustomerLookups);

            var customerLink = catalogContext.MaxioCustomerLinks.Single();
            Assert.AreEqual(555, customerLink.MaxioCustomerId);
            Assert.AreEqual(MaxioClaimStatus.Completed, customerLink.Status);
        }
    }
    [TestMethod]
    public async Task Subscribe_reconciles_ambiguous_write_by_finding_subscription()
    {
        var state = new StubState { CustomerExists = true, ThrowOnSubscriptionCreate = true };
        var handler = CreateStandardHandler(state);
        var (provider, userManager) = await CreateUserManagerAsync();

        using (provider)
        using (var catalogContext = CreateCatalogContext())
        {
            var service = CreateService(handler, catalogContext, userManager);
            var result = await service.SubscribeAsync(UserName, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

            Assert.IsFalse(result.Created);
            Assert.AreEqual(888, result.Subscription.Id);
            Assert.AreEqual(1, state.SubscriptionPosts);
            Assert.AreEqual(2, state.SubscriptionLookups);

            var claim = catalogContext.MaxioSubscriptionClaims.Single();
            Assert.AreEqual(888, claim.MaxioSubscriptionId);
            Assert.AreEqual(MaxioClaimStatus.Completed, claim.Status);
        }
    }

    [TestMethod]
    public async Task Subscribe_releases_claim_when_provider_rejects_with_422()
    {
        var state = new StubState { CustomerExists = true, SubscriptionRejected = true };
        var handler = CreateStandardHandler(state);
        var (provider, userManager) = await CreateUserManagerAsync();

        using (provider)
        using (var catalogContext = CreateCatalogContext())
        {
            var service = CreateService(handler, catalogContext, userManager);

            var ex = await Assert.ThrowsExceptionAsync<SubscriptionRequestException>(
                () => service.SubscribeAsync(UserName, "eshop-pro", Guid.NewGuid(), CancellationToken.None));

            Assert.AreEqual(422, ex.StatusCode);
            Assert.IsTrue(ex.Errors.Any(e => e.Contains("No payment method was on file")));
            Assert.AreEqual(0, catalogContext.MaxioSubscriptionClaims.Count());
        }
    }

    [TestMethod]
    public async Task MySubscriptions_returns_empty_when_customer_does_not_exist()
    {
        var handler = new StubHandler((request, _) =>
        {
            Assert.IsTrue(request.RequestUri!.AbsolutePath.Contains("customers/lookup.json"));
            return Json(HttpStatusCode.NotFound, "{\"errors\":[\"not found\"]}");
        });
        var (provider, userManager) = await CreateUserManagerAsync();

        using (provider)
        using (var catalogContext = CreateCatalogContext())
        {
            var service = CreateService(handler, catalogContext, userManager);
            var result = await service.ListMySubscriptionsAsync(UserName, Guid.NewGuid(), CancellationToken.None);

            Assert.AreEqual(0, result.Subscriptions.Count);
            Assert.IsFalse(result.IsTruncated);
            Assert.AreEqual(1, handler.Requests.Count);
        }
    }

    [TestMethod]
    public async Task MySubscriptions_lists_subscriptions_for_customer()
    {
        var state = new StubState { CustomerExists = true, SubscriptionExists = true };
        var handler = CreateStandardHandler(state);
        var (provider, userManager) = await CreateUserManagerAsync();

        using (provider)
        using (var catalogContext = CreateCatalogContext())
        {
            var service = CreateService(handler, catalogContext, userManager);
            var result = await service.ListMySubscriptionsAsync(UserName, Guid.NewGuid(), CancellationToken.None);

            Assert.AreEqual(1, result.Subscriptions.Count);
            Assert.AreEqual(777, result.Subscriptions[0].Id);
            Assert.AreEqual("eshop-pro", result.Subscriptions[0].PlanHandle);
            Assert.IsFalse(result.IsTruncated);
            var listRequest = handler.Requests.Single(r => r.Path.Contains("subscriptions.json") && r.Method == HttpMethod.Get);
            StringAssert.Contains(listRequest.Uri.Query, "customer_id=555");
        }
    }

    private static StubHandler CreateStandardHandler(StubState state)
    {
        return new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("products.json"))
            {
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new object[]
                {
                    new
                    {
                        product = new
                        {
                            id = 1,
                            handle = "eshop-pro",
                            name = "Pro Plan",
                            price_in_cents = 29900,
                            interval = 1,
                            interval_unit = "month",
                            require_credit_card = false,
                            taxable = false
                        }
                    }
                }));
            }

            if (path.Contains("customers/lookup.json"))
            {
                state.CustomerLookups++;
                return state.CustomerExists
                    ? Json(HttpStatusCode.OK, CustomerJson(555))
                    : Json(HttpStatusCode.NotFound, "{\"errors\":[\"not found\"]}");
            }

            if (path.Contains("customers.json") && request.Method == HttpMethod.Post)
            {
                state.CustomerPosts++;
                state.CustomerExists = true;
                if (state.ThrowOnCustomerCreate)
                {
                    throw new HttpRequestException("connection reset");
                }
                return Json(HttpStatusCode.Created, CustomerJson(555));
            }

            if (path.Contains("subscriptions/lookup.json"))
            {
                state.SubscriptionLookups++;
                var exists = state.SubscriptionExists || (state.ThrowOnSubscriptionCreate && state.SubscriptionPosts > 0);
                return exists
                    ? Json(HttpStatusCode.OK, SubscriptionJson(state.ThrowOnSubscriptionCreate ? 888 : 777))
                    : Json(HttpStatusCode.NotFound, "{\"errors\":[\"not found\"]}");
            }

            if (path.Contains("subscriptions.json") && request.Method == HttpMethod.Post)
            {
                state.SubscriptionPosts++;
                if (state.ThrowOnSubscriptionCreate)
                {
                    throw new HttpRequestException("connection reset");
                }

                if (state.SubscriptionRejected)
                {
                    return Json(HttpStatusCode.UnprocessableEntity,
                        "{\"errors\":[\"No payment method was on file for the $299.00 balance\"]}");
                }

                state.SubscriptionExists = true;
                return Json(HttpStatusCode.Created, SubscriptionJson(777));
            }

            if (path.Contains("subscriptions.json") && request.Method == HttpMethod.Get)
            {
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new[]
                {
                    JsonSerializer.Deserialize<JsonElement>(SubscriptionJson(777))
                }));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });
    }

    private static string CustomerJson(int id) =>
        $"{{\"customer\":{{\"id\":{id},\"reference\":\"{CustomerReference}\",\"email\":\"{UserName}\",\"first_name\":\"demo\",\"last_name\":\"user\"}}}}";

    private static string SubscriptionJson(int id) =>
        $"{{\"subscription\":{{\"id\":{id},\"reference\":\"{SubscriptionReference}\",\"state\":\"active\",\"product_price_in_cents\":29900,\"next_assessment_at\":\"2027-01-18T03:59:44+05:00\",\"current_period_ends_at\":\"2027-01-18T03:59:44+05:00\",\"payment_collection_method\":\"remittance\",\"customer\":{{\"id\":555,\"reference\":\"{CustomerReference}\",\"email\":\"{UserName}\"}},\"product\":{{\"id\":1,\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\",\"price_in_cents\":29900}}}}}}";

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static CatalogContext CreateCatalogContext(string? databaseName = null)
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(databaseName ?? $"catalog-{Guid.NewGuid()}")
            .Options;
        return new CatalogContext(options);
    }

    private static MaxioSubscriptionBillingService CreateService(
        HttpMessageHandler handler,
        CatalogContext catalogContext,
        UserManager<ApplicationUser> userManager)
    {
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var clientOptions = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(5)
        };
        clientOptions.Server.Production.Us.Site = "test-site";
        var client = new MaxioAdvancedBillingClient(httpClient, clientOptions);
        var options = new MaxioOptions
        {
            ApiKey = "test-api-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };

        return new MaxioSubscriptionBillingService(
            client, catalogContext, userManager, options, NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static async Task<(ServiceProvider Provider, UserManager<ApplicationUser> UserManager)> CreateUserManagerAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppIdentityDbContext>(options =>
            options.UseInMemoryDatabase($"identity-{Guid.NewGuid()}"));
        services.AddIdentityCore<ApplicationUser>()
            .AddEntityFrameworkStores<AppIdentityDbContext>();

        var provider = services.BuildServiceProvider();
        var userManager = provider.GetRequiredService<UserManager<ApplicationUser>>();
        var result = await userManager.CreateAsync(new ApplicationUser
        {
            UserName = UserName,
            Email = UserName
        });
        Assert.IsTrue(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));

        return (provider, userManager);
    }

    private sealed class StubState
    {
        public int CustomerPosts { get; set; }
        public int CustomerLookups { get; set; }
        public int SubscriptionPosts { get; set; }
        public int SubscriptionLookups { get; set; }
        public bool CustomerExists { get; set; }
        public bool SubscriptionExists { get; set; }
        public bool ThrowOnSubscriptionCreate { get; set; }
        public bool ThrowOnCustomerCreate { get; set; }
        public bool SubscriptionRejected { get; set; }
    }

    private sealed class CapturedRequest
    {
        public CapturedRequest(HttpMethod method, Uri uri, string? body)
        {
            Method = method;
            Uri = uri;
            Body = body;
        }

        public HttpMethod Method { get; }
        public Uri Uri { get; }
        public string Path => Uri.AbsolutePath;
        public string? Body { get; }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<CapturedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(request.Method, request.RequestUri!, body));

            var response = _responder(request, body);
            response.RequestMessage = request;
            return response;
        }
    }
}
