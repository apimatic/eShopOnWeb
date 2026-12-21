using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

/// <summary>
/// Unit tests for the Maxio subscription integration: plan listing, idempotent
/// customer provisioning, idempotent enrollment and error mapping. All Maxio
/// interaction is faked at the HTTP layer; the canned responses mirror the shapes
/// in the authoritative OpenAPI specification (maxio-spec/maxio).
/// </summary>
public class MaxioSubscriptionServiceTests
{
    private const string UserName = "demouser@microsoft.com";
    private const string CustomerReference = "eshoponweb:" + UserName;

    private const string FamilyListResponse = """
        [{"product_family":{"id":4242,"name":"eShopSubscribe","handle":"test-family","archived_at":null}}]
        """;

    private const string ProductListResponse = """
        [
          {"product":{"id":7126957,"name":"Pro Plan","handle":"eshop-pro","description":null,"price_in_cents":29900,"interval":1,"interval_unit":"month","taxable":false,"archived_at":null}},
          {"product":{"id":7126958,"name":"Basic Plan","handle":"basic-plan","description":null,"price_in_cents":2900,"interval":1,"interval_unit":"month","taxable":false,"archived_at":null}},
          {"product":{"id":9999,"name":"Old Plan","handle":"old-plan","description":null,"price_in_cents":100,"interval":1,"interval_unit":"month","taxable":false,"archived_at":"2026-01-01T00:00:00Z"}}
        ]
        """;

    private static string CustomerResponse(int id) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["reference"] = CustomerReference,
                ["email"] = UserName,
                ["first_name"] = "Demouser",
                ["last_name"] = "Subscriber"
            }
        });

    private static string SubscriptionResponse(int id, string handle, int productId, string state, string collectionMethod)
    {
        var isPro = handle == "eshop-pro";
        var priceInCents = isPro ? 29900 : 2900;

        return System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["subscription"] = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["state"] = state,
                ["product_price_in_cents"] = priceInCents,
                ["current_period_started_at"] = "2026-12-21T00:00:00Z",
                ["current_period_ends_at"] = "2027-01-21T00:00:00Z",
                ["next_assessment_at"] = "2027-01-21T00:00:00Z",
                ["activated_at"] = "2026-12-21T00:00:00Z",
                ["created_at"] = "2026-12-21T00:00:00Z",
                ["canceled_at"] = null,
                ["expires_at"] = null,
                ["payment_collection_method"] = collectionMethod,
                ["product"] = new Dictionary<string, object?>
                {
                    ["id"] = productId,
                    ["name"] = isPro ? "Pro Plan" : "Basic Plan",
                    ["handle"] = handle,
                    ["price_in_cents"] = priceInCents,
                    ["interval"] = 1,
                    ["interval_unit"] = "month",
                    ["taxable"] = false,
                    ["archived_at"] = null
                },
                ["customer"] = new Dictionary<string, object?>
                {
                    ["id"] = 55,
                    ["reference"] = CustomerReference,
                    ["email"] = UserName
                }
            }
        });
    }

    private static string EmptySubscriptionsResponse => "[]";

    private static MaxioOptions BuildOptions() => new()
    {
        ApiKey = "test-api-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "test-family",
        Environment = "US"
    };

    private static MaxioSubscriptionService BuildService(
        FakeMaxioHttpHandler handler,
        ApplicationUser? appUser = null,
        ClaimsPrincipal? user = null)
    {
        var client = new MaxioClient(new HttpClient(handler), Options.Create(BuildOptions()));

        var userManager = Substitute.For<UserManager<ApplicationUser>>(
            Substitute.For<IUserStore<ApplicationUser>>(),
            null, null, null, null, null, null, null, null);
        var identityUser = appUser ?? new ApplicationUser
        {
            Id = "identity-1",
            UserName = UserName,
            Email = UserName
        };
        userManager.FindByNameAsync(UserName).Returns(identityUser);

        var principal = user ?? new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.Name, UserName) }, authenticationType: "test"));

        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };

        return new MaxioSubscriptionService(
            client,
            Options.Create(BuildOptions()),
            new MemoryCache(new MemoryCacheOptions()),
            userManager,
            accessor,
            NullLogger<MaxioSubscriptionService>.Instance);
    }

    [Fact]
    public async Task ListPlansAsync_ReturnsNonArchivedPlansFromConfiguredFamily()
    {
        var handler = new FakeMaxioHttpHandler();
        handler.On("GET", "/product_families.json", _ => JsonResponse(FamilyListResponse));
        handler.On("GET", "/product_families/4242/products.json", _ => JsonResponse(ProductListResponse));

        var service = BuildService(handler);
        var plans = (await service.ListPlansAsync()).ToList();

        Assert.Equal(2, plans.Count); // archived plan filtered out
        var pro = plans.Single(p => p.Handle == "eshop-pro");
        Assert.Equal("Pro Plan", pro.Name);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal("299.00", pro.FormattedPrice);
        Assert.Equal(1, pro.Interval);
        Assert.Equal("month", pro.IntervalUnit);
    }

    [Fact]
    public async Task ListPlansAsync_SendsBasicAuthWithApiKeyAsUsername()
    {
        var handler = new FakeMaxioHttpHandler();
        handler.On("GET", "/product_families.json", _ => JsonResponse(FamilyListResponse));
        handler.On("GET", "/product_families/4242/products.json", _ => JsonResponse(ProductListResponse));

        var service = BuildService(handler);
        await service.ListPlansAsync();

        var request = handler.Requests.First(r => r.RequestUri!.AbsolutePath == "/product_families.json");
        var expected = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("test-api-key:x"));
        Assert.True(request.Headers.TryGetValues("Authorization", out var authValues));
        Assert.Equal($"Basic {expected}", authValues.Single());
        Assert.Equal(new Uri("https://test-site.chargify.com/product_families.json"), request.RequestUri);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_WhenUserHasNeither()
    {
        var handler = new FakeMaxioHttpHandler();
        handler.On("GET", "/customers/lookup.json", _ => new HttpResponseMessage(HttpStatusCode.NotFound));
        handler.On("POST", "/customers.json", _ => JsonResponse(CustomerResponse(55)));
        handler.On("GET", "/product_families.json", _ => JsonResponse(FamilyListResponse));
        handler.On("GET", "/product_families/4242/products.json", _ => JsonResponse(ProductListResponse));
        handler.On("GET", "/customers/55/subscriptions.json", _ => JsonResponse(EmptySubscriptionsResponse));
        handler.On("POST", "/subscriptions.json", _ => JsonResponse(SubscriptionResponse(9001, "eshop-pro", 7126957, "active", "remittance")));

        var service = BuildService(handler);
        var result = await service.SubscribeAsync("eshop-pro", null);

        Assert.True(result.Created);
        Assert.Equal(9001, result.Subscription.Id);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal("eshop-pro", result.Subscription.ProductHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 21, 0, 0, 0, TimeSpan.Zero), result.Subscription.NextAssessmentAt);

        var createCustomer = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/customers.json");
        var customerBody = handler.Bodies[handler.Requests.IndexOf(createCustomer)];
        Assert.Contains("\"reference\":\"" + CustomerReference + "\"", customerBody);
        Assert.Contains("\"email\":\"" + UserName + "\"", customerBody);

        var createSubscription = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json");
        var subscriptionBody = handler.Bodies[handler.Requests.IndexOf(createSubscription)];
        Assert.Contains("\"product_handle\":\"eshop-pro\"", subscriptionBody);
        Assert.Contains("\"customer_id\":55", subscriptionBody);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", subscriptionBody);
        Assert.Contains("\"reference\":\"" + CustomerReference + "eshop-pro\"", subscriptionBody);
    }

    [Fact]
    public async Task SubscribeAsync_IsIdempotent_WhenLiveSubscriptionAlreadyExists()
    {
        var handler = new FakeMaxioHttpHandler();
        handler.On("GET", "/customers/lookup.json", _ => JsonResponse(CustomerResponse(55)));
        handler.On("GET", "/product_families.json", _ => JsonResponse(FamilyListResponse));
        handler.On("GET", "/product_families/4242/products.json", _ => JsonResponse(ProductListResponse));
        handler.On("GET", "/customers/55/subscriptions.json",
            _ => JsonResponse("[" + SubscriptionResponse(9001, "eshop-pro", 7126957, "active", "remittance") + "]"));

        var service = BuildService(handler);
        var result = await service.SubscribeAsync("eshop-pro", null);

        Assert.False(result.Created);
        Assert.Equal(9001, result.Subscription.Id);
        Assert.DoesNotContain(handler.Requests, r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json");
        Assert.DoesNotContain(handler.Requests, r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/customers.json");
    }

    [Fact]
    public async Task SubscribeAsync_CreatesNewSubscription_WhenExistingOneWasCanceled()
    {
        var handler = new FakeMaxioHttpHandler();
        handler.On("GET", "/customers/lookup.json", _ => JsonResponse(CustomerResponse(55)));
        handler.On("GET", "/product_families.json", _ => JsonResponse(FamilyListResponse));
        handler.On("GET", "/product_families/4242/products.json", _ => JsonResponse(ProductListResponse));
        handler.On("GET", "/customers/55/subscriptions.json",
            _ => JsonResponse("[" + SubscriptionResponse(9001, "eshop-pro", 7126957, "canceled", "remittance") + "]"));
        handler.On("POST", "/subscriptions.json", _ => JsonResponse(SubscriptionResponse(9002, "eshop-pro", 7126957, "active", "remittance")));

        var service = BuildService(handler);
        var result = await service.SubscribeAsync("eshop-pro", null);

        Assert.True(result.Created);
        Assert.Equal(9002, result.Subscription.Id);
    }

    [Fact]
    public async Task SubscribeAsync_Throws_WhenPlanIsNotInConfiguredFamily()
    {
        var handler = new FakeMaxioHttpHandler();
        handler.On("GET", "/product_families.json", _ => JsonResponse(FamilyListResponse));
        handler.On("GET", "/product_families/4242/products.json", _ => JsonResponse(ProductListResponse));

        var service = BuildService(handler);
        await Assert.ThrowsAsync<MaxioPlanNotFoundException>(() => service.SubscribeAsync("no-such-plan", null));
    }

    [Fact]
    public async Task ListPlansAsync_Throws_WhenApiKeyIsMissing()
    {
        var handler = new FakeMaxioHttpHandler();
        var options = new MaxioOptions { Subdomain = "test-site", ProductFamilyHandle = "test-family" };

        var service = new MaxioSubscriptionService(
            new MaxioClient(new HttpClient(handler), Options.Create(options)),
            Options.Create(options),
            new MemoryCache(new MemoryCacheOptions()),
            Substitute.For<UserManager<ApplicationUser>>(Substitute.For<IUserStore<ApplicationUser>>(), null, null, null, null, null, null, null, null),
            new HttpContextAccessor(),
            NullLogger<MaxioSubscriptionService>.Instance);

        await Assert.ThrowsAsync<MaxioNotConfiguredException>(() => service.ListPlansAsync());
        Assert.Empty(handler.Requests); // no request should have been sent
    }

    [Fact]
    public async Task GetMySubscriptionsAsync_ReturnsEmpty_WhenUserHasNoMaxioCustomer()
    {
        var handler = new FakeMaxioHttpHandler();
        handler.On("GET", "/customers/lookup.json", _ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var service = BuildService(handler);
        var subscriptions = await service.GetMySubscriptionsAsync();

        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task GetMySubscriptionsAsync_ReturnsAllStatesForTheUser()
    {
        var handler = new FakeMaxioHttpHandler();
        handler.On("GET", "/customers/lookup.json", _ => JsonResponse(CustomerResponse(55)));
        handler.On("GET", "/customers/55/subscriptions.json",
            _ => JsonResponse("[" +
                SubscriptionResponse(9001, "eshop-pro", 7126957, "active", "remittance") + "," +
                SubscriptionResponse(9000, "basic-plan", 7126958, "canceled", "remittance") + "]"));

        var service = BuildService(handler);
        var subscriptions = (await service.GetMySubscriptionsAsync()).ToList();

        Assert.Equal(2, subscriptions.Count);
        Assert.All(subscriptions, s => Assert.Equal(CustomerReference, s.CustomerReference));
    }

    [Fact]
    public void ResolveBaseUri_FollowsSpecServerTemplates()
    {
        Assert.Equal(new Uri("https://acme-sandbox.chargify.com"),
            new MaxioOptions { Subdomain = "acme-sandbox", Environment = "US" }.ResolveBaseUri());
        Assert.Equal(new Uri("https://acme-sandbox.ebilling.maxio.com"),
            new MaxioOptions { Subdomain = "acme-sandbox", Environment = "EU" }.ResolveBaseUri());
        Assert.Equal(new Uri("https://override.example.com/billing"),
            new MaxioOptions { Subdomain = "ignored", BaseUrl = "https://override.example.com/billing" }.ResolveBaseUri());

        Assert.Throws<MaxioNotConfiguredException>(() => new MaxioOptions().ResolveBaseUri());
        Assert.Throws<MaxioNotConfiguredException>(() => new MaxioOptions { Subdomain = "x", Environment = "MARS" }.ResolveBaseUri());
        Assert.Throws<MaxioNotConfiguredException>(() => new MaxioOptions { BaseUrl = "not-a-url" }.ResolveBaseUri());
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
    };

    /// <summary>
    /// Fake HTTP layer that routes requests by method + absolute path and records
    /// every request (including its body) for assertions.
    /// </summary>
    private sealed class FakeMaxioHttpHandler : HttpMessageHandler
    {
        private readonly List<(string Method, string Path, Func<HttpRequestMessage, HttpResponseMessage> Responder)> _routes = new();

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> Bodies { get; } = new();

        public void On(string method, string path, Func<HttpRequestMessage, HttpResponseMessage> responder) =>
            _routes.Add((method, path, responder));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));

            var path = request.RequestUri!.AbsolutePath;
            var route = _routes.FirstOrDefault(r => r.Method == request.Method.Method && r.Path == path);
            if (route.Responder is null)
            {
                throw new InvalidOperationException($"No fake route for {request.Method} {path}");
            }

            return route.Responder(request);
        }
    }
}