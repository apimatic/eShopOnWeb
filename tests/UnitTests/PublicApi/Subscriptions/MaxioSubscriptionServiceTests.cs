using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Subscriptions;

public class MaxioSubscriptionServiceTests
{
    private const string UserName = "demouser@microsoft.com";
    private const string PlanFamilyJson = """[{"product_family":{"id":42,"handle":"test-family","name":"eShop"}}]""";
    private const string ProductsJson = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}},{"product":{"id":2,"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";

    [Fact]
    public async Task GetPlans_ListsPlansFromConfiguredFamily()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/product_families.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, PlanFamilyJson);
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var service = CreateService(handler);

        var result = await service.GetPlansAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.False(result.Truncated);
        Assert.Equal(2, result.Plans.Count);
        Assert.Equal("eshop-pro", result.Plans[0].PlanHandle);
        Assert.Equal(299m, result.Plans[0].Price);
        Assert.Equal("month", result.Plans[0].IntervalUnit);
        Assert.Contains(handler.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("/product_families/42/products.json", StringComparison.Ordinal) && r.RequestUri.Query.Contains("per_page=200"));
    }

    [Fact]
    public async Task GetPlans_MarksResultTruncatedAtPageCap()
    {
        var page = JsonSerializer.Serialize(Enumerable.Range(1, 200).Select(i => new
        {
            product = new
            {
                id = i,
                handle = $"plan-{i}",
                name = $"Plan {i}",
                price_in_cents = 100,
                interval = 1,
                interval_unit = "month"
            }
        }));
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/product_families.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, PlanFamilyJson);
            }

            return Json(HttpStatusCode.OK, page);
        });
        var service = CreateService(handler);

        var result = await service.GetPlansAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.True(result.Truncated);
        Assert.Equal(2000, result.Plans.Count);
        Assert.Equal(10, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/products.json", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscriptionOnce()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/product_families.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, PlanFamilyJson);
            }

            if (path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson);
            }

            if (path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            }

            if (path.EndsWith("/customers.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                return Json(HttpStatusCode.OK, """{"customer":{"id":555,"email":"demouser@microsoft.com","first_name":"demouser","last_name":"Customer","reference":"eshop-customer-test"}}""");
            }

            if (path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
            }

            if (path.EndsWith("/subscriptions.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                return Json(HttpStatusCode.OK, SubscriptionJson(777));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var service = CreateService(handler);

        var first = await service.SubscribeAsync(UserName, "eshop-pro", Guid.NewGuid(), CancellationToken.None);
        var second = await service.SubscribeAsync(UserName, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.False(first.AlreadySubscribed);
        Assert.Equal(777, first.Subscription.SubscriptionId);
        Assert.Equal("active", first.Subscription.State);
        Assert.Equal(29900, first.Subscription.PriceInCents);
        Assert.NotNull(first.Subscription.NextBillingAt);
        Assert.True(second.AlreadySubscribed);
        Assert.Equal(777, second.Subscription.SubscriptionId);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json", StringComparison.Ordinal)));
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json", StringComparison.Ordinal)));
        var subscriptionBody = handler.Bodies.First(b => b is not null && b.Contains("\"subscription\"", StringComparison.Ordinal));
        Assert.Contains("\"product_handle\":\"eshop-pro\"", subscriptionBody);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", subscriptionBody);
        Assert.Contains("\"reference\":\"eshop-subscription-", subscriptionBody);
    }

    [Fact]
    public async Task Subscribe_RejectsPlanNotInListedCatalog()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/product_families.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, PlanFamilyJson);
            }

            return Json(HttpStatusCode.OK, ProductsJson);
        });
        var service = CreateService(handler);

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(() =>
            service.SubscribeAsync(UserName, "not-a-listed-plan", Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(400, ex.StatusCode);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Subscribe_RejectsSecondRequestWhileClaimIsPending()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/product_families.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, PlanFamilyJson);
            }

            return Json(HttpStatusCode.OK, ProductsJson);
        });
        var (service, db) = CreateServiceWithContext(handler);
        var normalized = UserName.ToLowerInvariant();
        db.MaxioCustomerClaims.Add(new MaxioCustomerClaim
        {
            ClaimKey = $"customer:{Hash(normalized)}",
            UserName = normalized,
            Reference = "eshop-customer-test",
            Status = "Completed",
            MaxioCustomerId = 555,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        db.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim
        {
            ClaimKey = $"subscription:{Hash(normalized)}:{Hash("eshop-pro")[..40]}",
            UserName = normalized,
            PlanHandle = "eshop-pro",
            PlanName = "Pro Plan",
            Reference = "eshop-subscription-test",
            Status = "Pending",
            MaxioCustomerId = 555,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(() =>
            service.SubscribeAsync(UserName, "eshop-pro", Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(409, ex.StatusCode);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Subscribe_SettlesUnknownOutcomeBySubscriptionReference()
    {
        var postCount = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/product_families.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, PlanFamilyJson);
            }

            if (path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductsJson);
            }

            if (path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            }

            if (path.EndsWith("/customers.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                return Json(HttpStatusCode.OK, """{"customer":{"id":555,"email":"demouser@microsoft.com","first_name":"demouser","last_name":"Customer","reference":"eshop-customer-test"}}""");
            }

            if (path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                postCount++;
                if (postCount == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
                }

                return Json(HttpStatusCode.OK, SubscriptionJson(777));
            }

            if (path.EndsWith("/subscriptions.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                throw new HttpRequestException("connection reset");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var service = CreateService(handler);

        var result = await service.SubscribeAsync(UserName, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(777, result.Subscription.SubscriptionId);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json", StringComparison.Ordinal)));
        Assert.Equal(2, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task GetPlans_MapsMalformedSuccessResponseToBadGateway()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, "{}"));
        var service = CreateService(handler);

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(() =>
            service.GetPlansAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(502, ex.StatusCode);
    }

    private static MaxioSubscriptionService CreateService(StubHandler handler)
    {
        var (service, _) = CreateServiceWithContext(handler);
        return service;
    }

    private static (MaxioSubscriptionService Service, CatalogContext Db) CreateServiceWithContext(StubHandler handler)
    {
        var dbOptions = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new CatalogContext(dbOptions);
        var clientOptions = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Environment = ServerEnvironment.Us,
            Timeout = TimeSpan.FromSeconds(5)
        };
        clientOptions.Server.Production.Us.BaseUrl = "https://maxio.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, clientOptions);
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };
        var userManager = Substitute.For<UserManager<ApplicationUser>>(
            Substitute.For<IUserStore<ApplicationUser>>(),
            Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(),
            Array.Empty<IUserValidator<ApplicationUser>>(),
            Array.Empty<IPasswordValidator<ApplicationUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            null!,
            NullLogger<UserManager<ApplicationUser>>.Instance);
        userManager.FindByNameAsync(Arg.Any<string>()).Returns((ApplicationUser?)null);
        var service = new MaxioSubscriptionService(
            client, db, settings, userManager, NullLogger<MaxioSubscriptionService>.Instance);
        return (service, db);
    }

    private static string SubscriptionJson(int id) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"active\",\"product_price_in_cents\":29900,\"current_period_ends_at\":\"2027-01-18T00:00:00Z\",\"next_assessment_at\":\"2027-01-18T00:00:00Z\",\"product\":{\"id\":1,\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\"},\"customer\":{\"id\":555}}}";

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string?> Bodies { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
