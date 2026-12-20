using System;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest : SubscriptionApiTestBase
{
    [TestMethod]
    public async Task Plans_ReturnsConfiguredFamilyPlans()
    {
        var handler = new MaxioStubHandler((request, _) =>
            MaxioStubHandler.Is(request, "/products.json")
                ? MaxioStubHandler.Ok(ProductsJson())
                : MaxioStubHandler.NotFound());

        using var factory = CreateFactory(handler);
        var client = AuthorizedClient(factory);

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync())
            .FromJson<ListSubscriptionPlansResponse>();

        Assert.AreEqual(PlanHandle, model!.Plans.Plans.Single().Handle);
        Assert.AreEqual(29900L, model.Plans.Plans.Single().PriceInCents);
        Assert.IsFalse(model.Plans.Truncated);
    }

    [TestMethod]
    public async Task Plans_ReportTruncationAtPageCap()
    {
        var handler = new MaxioStubHandler((request, _) =>
            MaxioStubHandler.Is(request, "/products.json")
                ? MaxioStubHandler.Ok(FullPageJson())
                : MaxioStubHandler.NotFound());

        using var factory = CreateFactory(handler);
        var client = AuthorizedClient(factory);

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync())
            .FromJson<ListSubscriptionPlansResponse>();

        Assert.IsTrue(model!.Plans.Truncated);
        Assert.AreEqual(10, model.Plans.PageCount);
        Assert.AreEqual(2000, model.Plans.Plans.Count);
    }

    [TestMethod]
    public async Task DoubleClick_CreatesOneCustomerAndOneSubscription()
    {
        var customerCreated = false;
        var subscriptionCreated = false;
        var createCustomerCalls = 0;
        var createSubscriptionCalls = 0;
        const string subscriptionReference = "eshopsub-test";

        var handler = new MaxioStubHandler((request, _) =>
        {
            if (MaxioStubHandler.Is(request, "/products.json"))
            {
                return MaxioStubHandler.Ok(ProductsJson());
            }

            if (MaxioStubHandler.Is(request, "/customers/lookup.json"))
            {
                return customerCreated
                    ? MaxioStubHandler.Ok(CustomerJson())
                    : MaxioStubHandler.NotFound();
            }

            if (request.Method == HttpMethod.Post && MaxioStubHandler.Is(request, "/customers.json"))
            {
                createCustomerCalls++;
                customerCreated = true;
                return MaxioStubHandler.Created(CustomerJson());
            }

            if (request.Method == HttpMethod.Post && MaxioStubHandler.Is(request, "/subscriptions.json"))
            {
                createSubscriptionCalls++;
                subscriptionCreated = true;
                return MaxioStubHandler.Created(SubscriptionJson(subscriptionReference));
            }

            if (MaxioStubHandler.Is(request, "/subscriptions/lookup.json"))
            {
                return subscriptionCreated
                    ? MaxioStubHandler.Ok(SubscriptionJson(subscriptionReference))
                    : MaxioStubHandler.NotFound();
            }

            if (MaxioStubHandler.Is(request, $"/customers/{CustomerId}/subscriptions.json"))
            {
                return MaxioStubHandler.Ok(subscriptionCreated
                    ? $"[{SubscriptionJson(subscriptionReference)}]"
                    : "[]");
            }

            return MaxioStubHandler.NotFound();
        });

        using var factory = CreateFactory(handler);
        var client = await AuthorizedClientForNewUserAsync(factory);

        var first = await client.PostAsync("api/subscriptions", SubscriptionRequestJson());
        var second = await client.PostAsync("api/subscriptions", SubscriptionRequestJson());
        first.EnsureSuccessStatusCode();
        second.EnsureSuccessStatusCode();

        var firstModel = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        var secondModel = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        Assert.AreEqual(SubscriptionId, firstModel!.Subscription!.SubscriptionId);
        Assert.AreEqual(firstModel.Subscription.SubscriptionId, secondModel!.Subscription!.SubscriptionId);
        Assert.AreEqual(1, createCustomerCalls);
        Assert.AreEqual(1, createSubscriptionCalls);

        var subscriptionRequestIndex = handler.Requests.FindIndex(request =>
            request.Method == HttpMethod.Post && MaxioStubHandler.Is(request, "/subscriptions.json"));
        var subscriptionBody = handler.Bodies[subscriptionRequestIndex];
        StringAssert.Contains(subscriptionBody, "\"payment_collection_method\":\"invoice\"");
        Assert.IsFalse(subscriptionBody!.Contains("payment_profile", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(subscriptionBody.Contains("credit_card_attributes", StringComparison.OrdinalIgnoreCase));

        var mine = await client.GetAsync("api/my-subscriptions");
        mine.EnsureSuccessStatusCode();
        var mineModel = (await mine.Content.ReadAsStringAsync()).FromJson<MySubscriptionsResponse>();
        Assert.AreEqual(1, mineModel!.Subscriptions.Subscriptions.Count);
    }

    [TestMethod]
    public async Task AmbiguousWrites_AreSettledByProviderLookup()
    {
        var customerCreated = false;
        var subscriptionCreated = false;
        const string subscriptionReference = "eshopsub-test";

        var handler = new MaxioStubHandler((request, _) =>
        {
            if (MaxioStubHandler.Is(request, "/products.json"))
            {
                return MaxioStubHandler.Ok(ProductsJson());
            }

            if (MaxioStubHandler.Is(request, "/customers/lookup.json"))
            {
                return customerCreated
                    ? MaxioStubHandler.Ok(CustomerJson())
                    : MaxioStubHandler.NotFound();
            }

            if (request.Method == HttpMethod.Post && MaxioStubHandler.Is(request, "/customers.json"))
            {
                customerCreated = true;
                throw new HttpRequestException("connection reset after customer write");
            }

            if (request.Method == HttpMethod.Post && MaxioStubHandler.Is(request, "/subscriptions.json"))
            {
                subscriptionCreated = true;
                throw new HttpRequestException("connection reset after subscription write");
            }

            if (MaxioStubHandler.Is(request, "/subscriptions/lookup.json"))
            {
                return subscriptionCreated
                    ? MaxioStubHandler.Ok(SubscriptionJson(subscriptionReference))
                    : MaxioStubHandler.NotFound();
            }

            return MaxioStubHandler.NotFound();
        });

        using var factory = CreateFactory(handler);
        var client = await AuthorizedClientForNewUserAsync(factory);

        var response = await client.PostAsync("api/subscriptions", SubscriptionRequestJson());
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.AreEqual(SubscriptionId, model!.Subscription!.SubscriptionId);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(29900L, model.Subscription.PriceInCents);
    }

    [TestMethod]
    public async Task Plans_RequireAuthentication()
    {
        using var factory = CreateFactory(new MaxioStubHandler((_, _) => MaxioStubHandler.NotFound()));
        var client = factory.CreateClient();

        var response = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<HttpClient> AuthorizedClientForNewUserAsync(WebApplicationFactory<Program> factory)
    {
        var userName = $"sub-{Guid.NewGuid():N}@example.com";
        using (var scope = factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await userManager.CreateAsync(
                new ApplicationUser { UserName = userName, Email = userName },
                AuthorizationConstants.DEFAULT_PASSWORD);
            Assert.IsTrue(result.Succeeded, "Could not create the test subscription user.");
        }

        var client = CreateHttpsClient(factory);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", TokenFor(userName));
        return client;
    }

    private static string TokenFor(string userName)
    {
        var claims = new[] { new Claim(ClaimTypes.Name, userName) };
        var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var token = new JwtSecurityTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(key),
                SecurityAlgorithms.HmacSha256Signature)
        });
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static HttpClient AuthorizedClient(WebApplicationFactory<Program> factory)
    {
        var client = CreateHttpsClient(factory);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static HttpClient CreateHttpsClient(WebApplicationFactory<Program> factory)
    {
        // Start on https so UseHttpsRedirection does not issue a cross-port redirect,
        // which would strip the Authorization header from the followed request.
        return factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
    }

    private static StringContent SubscriptionRequestJson() =>
        Json(JsonSerializer.Serialize(new { planHandle = PlanHandle }));

    private static string FullPageJson()
    {
        var products = Enumerable.Range(1, 200)
            .Select(index => "{\"product\":{\"handle\":\"plan-" + index
                + "\",\"name\":\"Plan " + index + "\",\"price_in_cents\":100}}");
        return $"[{string.Join(",", products)}]";
    }
}
