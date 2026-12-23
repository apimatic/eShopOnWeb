using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioSubscriptionServiceTests
{
    private readonly FakeMaxio _maxio = new();
    private readonly Subscriber _shopper = new("shopper@example.com", "shopper@example.com");

    /// <summary>Each call builds a separate app instance; all of them share one Maxio site.</summary>
    private ISubscriptionService CreateService(params (string Key, string? Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "eshop-subscribe"
        };
        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptions(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        return services.BuildServiceProvider().GetRequiredService<ISubscriptionService>();
    }

    [Fact]
    public async Task ListsPlansOfTheConfiguredFamily()
    {
        _maxio.AddProduct(handle: null, "No handle", 100);

        var plans = await CreateService().ListPlansAsync();

        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, plans.Select(plan => plan.Handle));
        Assert.Equal((299.00m, 1, "month"), (plans[1].Price, plans[1].Interval, plans[1].IntervalUnit));
    }

    [Fact]
    public async Task ListsPlansBeyondTheFirstPage()
    {
        for (var i = 0; i < 200; i++)
        {
            _maxio.AddProduct($"plan-{i}", $"Plan {i}", 100);
        }

        Assert.Equal(202, (await CreateService().ListPlansAsync()).Count);
    }

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndAuthenticatesPerTheSpec()
    {
        await CreateService().ListPlansAsync();

        var request = _maxio.Requests[0];
        Assert.Equal("https://acme.chargify.com/product_families/handle:eshop-subscribe/products.json?page=1&per_page=200", request.RequestUri!.AbsoluteUri);
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Headers.Authorization!.Parameter);
    }

    [Theory]
    [InlineData("http://localhost:9999/maxio")]
    [InlineData("http://localhost:9999/maxio/")]
    public async Task UsesBaseUrlInsteadOfTheSubdomainWhenSet(string baseUrl)
    {
        _maxio.Intercept = _ => FakeMaxio.Respond(HttpStatusCode.OK, "[]");

        await CreateService(("Maxio:BaseUrl", baseUrl), ("Maxio:Subdomain", null)).ListPlansAsync();

        Assert.StartsWith("http://localhost:9999/maxio/product_families/", _maxio.Requests[0].RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("Maxio:ApiKey", null)]
    [InlineData("Maxio:ProductFamilyHandle", "")]
    [InlineData("Maxio:Subdomain", null)]
    [InlineData("Maxio:Subdomain", "evil.example.com/")]
    [InlineData("Maxio:BaseUrl", "not-a-url")]
    public void RefusesInvalidSettings(string key, string? value)
    {
        var exception = Assert.Throws<OptionsValidationException>(() => CreateService((key, value)));
        Assert.Contains(key, exception.Message);
    }

    [Fact]
    public async Task SubscribesANewShopper()
    {
        var result = await CreateService().SubscribeAsync(_shopper, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(("eshop-pro", "Pro Plan", 299.00m, "USD", "active"), (result.Subscription.PlanHandle,
            result.Subscription.PlanName, result.Subscription.Price, result.Subscription.Currency, result.Subscription.State));
        Assert.Equal(DateTimeOffset.Parse("2027-01-01T00:00:00+05:00"), result.Subscription.NextBillingDate);
        Assert.Equal("shopper@example.com", (string?)Assert.Single(_maxio.Customers)["email"]);
    }

    [Fact]
    public async Task SubscribingAgainReturnsTheExistingSubscription()
    {
        var first = await CreateService().SubscribeAsync(_shopper, "eshop-pro");
        var second = await CreateService().SubscribeAsync(_shopper with { UserName = "SHOPPER@example.com" }, "ESHOP-PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_maxio.Customers);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription(int appInstances)
    {
        _maxio.SubscriptionCreationTime = TimeSpan.FromMilliseconds(200);
        var instances = Enumerable.Range(0, appInstances).Select(_ => CreateService()).ToList();

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(i => Task.Run(() => instances[i % appInstances].SubscribeAsync(_shopper, "eshop-pro"))));

        Assert.Single(_maxio.Customers);
        Assert.Single(_maxio.Subscriptions);
        Assert.Single(results, result => result.Created);
        Assert.Single(results.Select(result => result.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task WaitsForASubscriptionThatIsStillBeingCreated()
    {
        await CreateService().SubscribeAsync(_shopper, "eshop-pro");
        _maxio.Subscriptions[0]["state"] = "pending";
        var lists = 0;
        _maxio.Intercept = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Get && ++lists == 2)
            {
                _maxio.Subscriptions[0]["state"] = "active";
            }
            return null;
        };

        var result = await CreateService().SubscribeAsync(_shopper, "eshop-pro");

        Assert.Equal("active", result.Subscription.State);
        Assert.Single(_maxio.Subscriptions);
    }

    [Theory]
    [InlineData("canceled", true)]
    [InlineData("expired", true)]
    [InlineData("past_due", false)]
    [InlineData("on_hold", false)]
    public async Task OnlyAnEndedSubscriptionCanBeFollowedByANewOne(string state, bool expectNew)
    {
        await CreateService().SubscribeAsync(_shopper, "eshop-pro");
        _maxio.Subscriptions[0]["state"] = state;

        var result = await CreateService().SubscribeAsync(_shopper, "eshop-pro");

        Assert.Equal(expectNew, result.Created);
        Assert.Equal(expectNew ? 2 : 1, _maxio.Subscriptions.Count);
    }

    [Fact]
    public async Task RetryAfterALostResponseFindsTheSubscriptionThatWasCreated()
    {
        _maxio.LoseSubscriptionResponses = true;
        var exception = await Assert.ThrowsAsync<BillingProviderException>(() => CreateService().SubscribeAsync(_shopper, "eshop-pro"));
        _maxio.LoseSubscriptionResponses = false;

        var retry = await CreateService().SubscribeAsync(_shopper, "eshop-pro");

        Assert.True(exception.IsTransient);
        Assert.False(retry.Created);
        Assert.Single(_maxio.SubscriptionPosts); // neither the client nor the retry repeated the write
        Assert.Single(_maxio.Subscriptions);
    }

    [Fact]
    public async Task UnknownPlanCreatesNothing()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => CreateService().SubscribeAsync(_shopper, "nope"));

        Assert.Empty(_maxio.Customers);
    }

    [Theory]
    [InlineData("""{"errors":["Email: must be a valid email address"]}""", "Email: must be a valid email address")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task ReportsWhyMaxioRejectedTheRequest(string body, string expected)
    {
        _maxio.Intercept = request => request.Method == HttpMethod.Post ? FakeMaxio.Respond(HttpStatusCode.UnprocessableEntity, body) : null;

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => CreateService().SubscribeAsync(_shopper, "eshop-pro"));

        Assert.Equal(expected, Assert.Single(exception.Errors));
    }

    [Fact]
    public async Task DoesNotSidestepThePaymentMethodAPlanRequires()
    {
        _maxio.AddProduct("card-plan", "Card Plan", 1000)["require_credit_card"] = true;

        await Assert.ThrowsAsync<BillingRejectedException>(() => CreateService().SubscribeAsync(_shopper, "card-plan"));

        Assert.Empty(_maxio.Subscriptions);
    }

    [Fact]
    public async Task RetriesReadsThatFailTransiently()
    {
        var failures = 0;
        _maxio.Intercept = _ => failures++ < 2 ? FakeMaxio.Respond(HttpStatusCode.ServiceUnavailable) : null;

        Assert.Equal(2, (await CreateService().ListPlansAsync()).Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false, 1)]
    [InlineData(HttpStatusCode.NotFound, false, 1)]
    [InlineData(HttpStatusCode.InternalServerError, true, 3)]
    [InlineData(HttpStatusCode.OK, false, 1)] // with a body that is not JSON
    public async Task ReportsProviderFailuresWithoutDetails(HttpStatusCode statusCode, bool isTransient, int requests)
    {
        _maxio.Intercept = _ => FakeMaxio.Respond(statusCode, "<html>secret detail</html>");

        var exception = await Assert.ThrowsAsync<BillingProviderException>(() => CreateService().ListPlansAsync());

        Assert.Equal(isTransient, exception.IsTransient);
        Assert.DoesNotContain("secret detail", exception.Message);
        Assert.Equal(requests, _maxio.Requests.Count);
    }

    [Fact]
    public async Task ListsSubscriptionsNewestFirstWithoutABillingDateForEndedOnes()
    {
        var service = CreateService();
        await service.SubscribeAsync(_shopper, "eshop-pro");
        await service.SubscribeAsync(_shopper, "basic-plan");
        await service.SubscribeAsync(new Subscriber("other@example.com", "other@example.com"), "basic-plan");
        _maxio.Subscriptions[0]["state"] = "canceled";

        var subscriptions = await service.ListSubscriptionsAsync(_shopper);

        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, subscriptions.Select(subscription => subscription.PlanHandle));
        Assert.NotNull(subscriptions[0].NextBillingDate);
        Assert.Null(subscriptions[1].NextBillingDate);
    }

    [Fact]
    public async Task ListingSubscriptionsOfAShopperUnknownToMaxioCreatesNothing()
    {
        Assert.Empty(await CreateService().ListSubscriptionsAsync(_shopper));
        Assert.Empty(_maxio.Customers);
    }
}
