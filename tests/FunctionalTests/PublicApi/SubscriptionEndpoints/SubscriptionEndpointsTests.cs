using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.eShopWeb.TestSupport.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.FunctionalTests.PublicApi.SubscriptionEndpoints;

public class SubscriptionEndpointsTests : IDisposable
{
    private readonly SubscriptionApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Theory]
    [InlineData("GET", "api/subscription-plans")]
    [InlineData("POST", "api/subscriptions")]
    [InlineData("GET", "api/my-subscriptions")]
    public async Task EveryRouteRequiresABearerToken(string method, string route)
    {
        var client = _factory.CreateClient();
        var request = new HttpRequestMessage(new HttpMethod(method), route);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "pro" });
        }

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_factory.Maxio.Requests);
    }

    [Theory]
    [InlineData("GET", "api/my-subscriptions")]
    [InlineData("POST", "api/subscriptions")]
    public async Task ATokenForAnAccountThatDoesNotExistIsRejected(string method, string route)
    {
        var client = _factory.CreateClientFor("ghost@example.com");
        var request = new HttpRequestMessage(new HttpMethod(method), route) { Content = method == "POST" ? JsonContent.Create(new { planHandle = "pro" }) : null };

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_factory.Maxio.Customers);
    }

    [Fact]
    public async Task ListsThePlans()
    {
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var response = await client.GetAsync("api/subscription-plans");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        var plans = JsonNode.Parse(raw)!["subscriptionPlans"]!.AsArray();
        Assert.Equal(new[] { "basic", "pro" }, plans.Select(plan => (string?)plan!["handle"]));
        var pro = plans[1]!;
        Assert.Equal("Pro Plan", (string?)pro["name"]);
        Assert.Equal(29900, pro["priceInCents"]!.GetValue<long>());
        Assert.Equal("USD", (string?)pro["currency"]);
        Assert.Equal(1, pro["interval"]!.GetValue<int>());
        Assert.Equal("month", (string?)pro["intervalUnit"]);
        Assert.False(pro["paymentMethodRequired"]!.GetValue<bool>());
        Assert.Contains("\"price\":299.00", raw);
    }

    [Fact]
    public async Task SubscribingEnrolsTheCallerAndShowsUpInTheirAccount()
    {
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var created = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("api/my-subscriptions", created.Headers.Location!.OriginalString);
        var body = JsonNode.Parse(await created.Content.ReadAsStringAsync())!;
        Assert.True(body["created"]!.GetValue<bool>());
        var subscription = body["subscription"]!;
        Assert.Equal("active", (string?)subscription["state"]);
        Assert.True(subscription["isOngoing"]!.GetValue<bool>());
        Assert.Equal("pro", (string?)subscription["planHandle"]);
        Assert.Equal("Pro Plan", (string?)subscription["planName"]);
        Assert.Equal(29900, subscription["priceInCents"]!.GetValue<long>());
        Assert.Equal(299.00m, subscription["price"]!.GetValue<decimal>());
        Assert.Equal("USD", (string?)subscription["currency"]);
        Assert.Equal(DateTimeOffset.Parse("2027-01-23T15:40:14+05:00"), subscription["nextBillingAt"]!.GetValue<DateTimeOffset>());

        // The Maxio customer is keyed by the caller's identity from the token, never by anything in the body.
        var customer = Assert.Single(_factory.Maxio.Customers);
        Assert.Equal("eshoponweb-buyer:demouser@microsoft.com", (string?)customer["reference"]);
        Assert.Equal("demouser@microsoft.com", (string?)customer["email"]);

        var mine = JsonNode.Parse(await client.GetStringAsync("api/my-subscriptions"))!["subscriptions"]!.AsArray();
        Assert.Equal(subscription["id"]!.GetValue<long>(), Assert.Single(mine)!["id"]!.GetValue<long>());
    }

    [Fact]
    public async Task RepeatingTheRequestIsSafe()
    {
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        // Same account signed in with different casing, plan addressed by id through the alias.
        var planId = _factory.Maxio.Subscriptions.Single()["product"]!["id"]!.GetValue<long>();
        var third = await _factory.CreateClientFor("DemoUser@Microsoft.com").PostAsJsonAsync("api/subscriptions", new { productId = planId });

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        var ids = new[] { first, second, third }
            .Select(response => JsonNode.Parse(response.Content.ReadAsStringAsync().Result)!["subscription"]!["id"]!.GetValue<long>())
            .Distinct();
        Assert.Single(ids);
        Assert.False(JsonNode.Parse(await second.Content.ReadAsStringAsync())!["created"]!.GetValue<bool>());
        Assert.Single(_factory.Maxio.Customers);
        Assert.Single(_factory.Maxio.Subscriptions);
    }

    [Fact]
    public async Task ADoubleClickNeverCreatesTwoCustomersOrSubscriptions()
    {
        _factory.Maxio.WriteLatency = TimeSpan.FromMilliseconds(25);
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" })));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        Assert.Equal(7, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
        Assert.Single(_factory.Maxio.Customers);
        Assert.Single(_factory.Maxio.Subscriptions);
    }

    [Fact]
    public async Task ShoppersOnlySeeTheirOwnSubscriptions()
    {
        var demo = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);
        var admin = _factory.CreateClientFor(SubscriptionApiFactory.AdminUser);

        await demo.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        await admin.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic" });

        var demoSubscriptions = JsonNode.Parse(await demo.GetStringAsync("api/my-subscriptions"))!["subscriptions"]!.AsArray();
        var adminSubscriptions = JsonNode.Parse(await admin.GetStringAsync("api/my-subscriptions"))!["subscriptions"]!.AsArray();

        Assert.Equal("pro", (string?)Assert.Single(demoSubscriptions)!["planHandle"]);
        Assert.Equal("basic", (string?)Assert.Single(adminSubscriptions)!["planHandle"]);
        Assert.Equal(2, _factory.Maxio.Customers.Count);
    }

    [Fact]
    public async Task MySubscriptionsIsEmptyBeforeSubscribingAndCreatesNoCustomer()
    {
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var body = JsonNode.Parse(await client.GetStringAsync("api/my-subscriptions"))!;

        Assert.Empty(body["subscriptions"]!.AsArray());
        Assert.Empty(_factory.Maxio.Customers);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"planHandle\":\"  \"}")]
    [InlineData("{\"planHandle\":\"pro\",\"planId\":1}")]
    [InlineData("{\"planId\":0}")]
    [InlineData("{\"planHandle\":\"pro\",\"productHandle\":\"basic\"}")]
    [InlineData("")]
    public async Task AnUnusablePlanSelectionIsAValidationProblem(string json)
    {
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);
        var content = json.Length == 0 ? null : new StringContent(json, Encoding.UTF8, "application/json");

        var response = await client.PostAsync("api/subscriptions", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        Assert.NotNull(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["errors"]);
        Assert.Empty(_factory.Maxio.Customers);
    }

    [Fact]
    public async Task AMalformedBodyIsABadRequest()
    {
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var response = await client.PostAsync("api/subscriptions", new StringContent("{not json", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AnUnknownPlanIsNotFound()
    {
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "platinum" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        Assert.Empty(_factory.Maxio.Customers);
    }

    [Fact]
    public async Task ARefusalByTheBillingSystemIsUnprocessableWithItsReasons()
    {
        _factory.Maxio.AddProduct("card-only", "Card Only Plan", 4200, requireCreditCard: true);
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "card-only" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("No payment method was on file for the $42.00 balance", (string?)Assert.Single(problem["errors"]!.AsArray()));
    }

    [Fact]
    public async Task ABillingOutageIsServiceUnavailableWithRetryAfter()
    {
        _factory.Maxio.Intercept = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        // The read was retried by the resilience handler before giving up.
        Assert.Equal(3, _factory.Maxio.Requests.Count);
    }

    [Fact]
    public async Task RejectedMaxioCredentialsAreABadGatewayAndTheKeyIsNeverExposed()
    {
        _factory.MaxioSettings["Maxio:ApiKey"] = "a-wrong-and-secret-key";
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var response = await client.GetAsync("api/subscription-plans");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("a-wrong-and-secret-key", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WithoutMaxioSettingsTheRestOfTheApiWorksAndBillingReportsUnavailable()
    {
        _factory.MaxioSettings["Maxio:ApiKey"] = "";
        _factory.MaxioSettings["Maxio:BaseUrl"] = "";
        _factory.MaxioSettings["Maxio:ProductFamilyHandle"] = "";
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var catalog = await client.GetAsync("api/catalog-brands");
        var plans = await client.GetAsync("api/subscription-plans");
        var subscribe = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.Equal(HttpStatusCode.OK, catalog.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, plans.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, subscribe.StatusCode);
        Assert.Empty(_factory.Maxio.Requests);
    }

    [Fact]
    public async Task TheSubdomainIsIgnoredWhenABaseUrlIsConfigured()
    {
        _factory.MaxioSettings["Maxio:Subdomain"] = "some-other-site";
        var client = _factory.CreateClientFor(SubscriptionApiFactory.DemoUser);

        var response = await client.GetAsync("api/subscription-plans");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
