using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Tests.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioSubscriptionServiceTests
{
    private const string UserName = "Jane.Doe@example.com";

    private readonly FakeMaxioSite _site = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:Subdomain"] = "test-site",
        ["Maxio:ProductFamilyHandle"] = "test-family"
    };

    // Uses the production registrations, replacing only the network and the user store.
    private ISubscriptionService CreateService()
    {
        var directory = Substitute.For<ISubscriberDirectory>();
        directory.FindAsync(UserName).Returns(new Subscriber(UserName, UserName));
        directory.FindAsync("other@example.com").Returns(new Subscriber("other@example.com", "other@example.com"));

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(_settings).Build());
        services.AddLogging();
        services.AddMaxioSubscriptions();
        services.AddSingleton(directory);
        services.AddHttpClient<IMaxioClient, MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _site);
        return services.BuildServiceProvider().GetRequiredService<ISubscriptionService>();
    }

    [Fact]
    public async Task ListPlansReturnsFamilyProductsCheapestFirst()
    {
        var plans = await CreateService().ListPlansAsync();

        Assert.Equal(new[] { "test-card-only", "test-basic", "test-pro" }, plans.Select(p => p.Handle));
        var pro = plans[2];
        Assert.Equal((299.00m, "USD", 1, "month", false), (pro.Price, pro.Currency, pro.Interval, pro.IntervalUnit, pro.RequiresPaymentMethod));
        Assert.True(plans[0].RequiresPaymentMethod);
    }

    [Fact]
    public async Task ListPlansReadsEveryPage()
    {
        _site.Products.Clear();
        _site.Products.AddRange(Enumerable.Range(1, 201).Select(i => FakeMaxioSite.Product($"plan-{i}", $"Plan {i}", i)));

        Assert.Equal(201, (await CreateService().ListPlansAsync()).Count);
    }

    [Fact]
    public async Task ListPlansStillWorksWhenCurrencyIsUnavailable()
    {
        _site.Intercept = r => r.RequestUri!.AbsolutePath == "/site.json" ? new HttpResponseMessage(HttpStatusCode.NotFound) : null;

        var plans = await CreateService().ListPlansAsync();

        Assert.Equal(3, plans.Count);
        Assert.All(plans, plan => Assert.Null(plan.Currency));
    }

    [Fact]
    public async Task RequestsUseSubdomainHostAndBasicAuth()
    {
        await CreateService().ListPlansAsync();

        var request = _site.Requests[0];
        Assert.Equal("https://test-site.chargify.com/product_families/handle:test-family/products.json?page=1&per_page=200", request.RequestUri!.AbsoluteUri);
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal("test-key:x", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
    }

    [Theory]
    [InlineData("http://localhost:9999/maxio", "http://localhost:9999/maxio/product_families/")]
    [InlineData("https://acme.ebilling.maxio.com/", "https://acme.ebilling.maxio.com/product_families/")]
    public async Task BaseUrlOverridesSubdomain(string baseUrl, string expectedPrefix)
    {
        _settings["Maxio:BaseUrl"] = baseUrl;
        _settings.Remove("Maxio:Subdomain");
        _site.Intercept = _ => FakeMaxioSite.Json(HttpStatusCode.OK, new JsonArray());

        await CreateService().ListPlansAsync();

        Assert.StartsWith(expectedPrefix, _site.Requests[0].RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("Maxio:ApiKey", null)]
    [InlineData("Maxio:ProductFamilyHandle", "")]
    [InlineData("Maxio:Subdomain", null)]
    [InlineData("Maxio:Subdomain", "evil.example/")]
    [InlineData("Maxio:BaseUrl", "not a url")]
    public async Task InvalidSettingsAreReportedAsUnavailableWithoutCallingMaxio(string key, string? value)
    {
        _settings[key] = value;

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateService().ListPlansAsync());

        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task SubscribeCreatesCustomerAndSubscription()
    {
        var result = await CreateService().SubscribeAsync(UserName, "test-pro");

        Assert.True(result.Created);
        Assert.Equal(("test-pro", "Test Pro", 299.00m, "active"),
            (result.Subscription.PlanHandle, result.Subscription.PlanName, result.Subscription.Price, result.Subscription.State));
        Assert.Equal(DateTimeOffset.Parse("2030-02-01T05:00:00Z"), result.Subscription.NextBillingDate);

        var customer = Assert.Single(_site.Customers);
        Assert.Equal("eshoponweb:jane.doe@example.com", (string?)customer["reference"]);
        Assert.Equal(("Jane", "Doe", UserName), ((string?)customer["first_name"], (string?)customer["last_name"], (string?)customer["email"]));
    }

    [Fact]
    public async Task SubscribeAgainReturnsExistingSubscription()
    {
        var first = await CreateService().SubscribeAsync(UserName, "test-pro");
        var second = await CreateService().SubscribeAsync(UserName, "TEST-PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_site.Subscriptions);
    }

    [Fact]
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        // Separate services share nothing in process, as with several application instances.
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => CreateService().SubscribeAsync(UserName, "test-pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(_site.Customers);
        Assert.Single(_site.Subscriptions);
    }

    [Fact]
    public async Task SubscribeRecoversWhenTheCreateResponsesAreLost()
    {
        _site.InterceptResponse = (request, response) =>
            request.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : response;

        var result = await CreateService().SubscribeAsync(UserName, "test-pro");

        Assert.Equal("active", result.Subscription.State);
        Assert.Single(_site.Customers);
        Assert.Single(_site.Subscriptions);
        Assert.Equal(1, _site.CountRequests(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task SubscribeWaitsForACompetingCreateToBecomeVisible()
    {
        var service = CreateService();
        await service.SubscribeAsync(UserName, "test-pro");
        var lookups = 0;
        _site.Intercept = request => request.RequestUri!.AbsolutePath switch
        {
            // The list does not show the competitor's subscription yet, and the first lookup misses it too.
            var path when path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Get => FakeMaxioSite.Json(HttpStatusCode.OK, new JsonArray()),
            "/subscriptions/lookup.json" when lookups++ == 0 => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => null
        };

        var result = await service.SubscribeAsync(UserName, "test-pro");

        Assert.False(result.Created);
        Assert.Single(_site.Subscriptions);
    }

    [Fact]
    public async Task SubscribeWaitsForAPendingSubscriptionToBecomeActive()
    {
        var service = CreateService();
        await service.SubscribeAsync(UserName, "test-pro");
        _site.Subscriptions[0]["state"] = "pending";
        var lookups = 0;
        _site.Intercept = request =>
        {
            if (request.RequestUri!.AbsolutePath == "/subscriptions/lookup.json" && ++lookups == 2) _site.Subscriptions[0]["state"] = "active";
            return null;
        };

        var result = await service.SubscribeAsync(UserName, "test-pro");

        Assert.Equal((false, "active", 2), (result.Created, result.Subscription.State, lookups));
    }

    [Theory]
    [InlineData("canceled", true)]
    [InlineData("expired", true)]
    [InlineData("past_due", false)]
    [InlineData("on_hold", false)]
    public async Task SubscribeCreatesANewSubscriptionOnlyAfterThePreviousOneEnded(string state, bool expectNew)
    {
        var service = CreateService();
        await service.SubscribeAsync(UserName, "test-pro");
        _site.Subscriptions[0]["state"] = state;

        var result = await service.SubscribeAsync(UserName, "test-pro");

        Assert.Equal(expectNew, result.Created);
        Assert.Equal(expectNew ? 2 : 1, _site.Subscriptions.Count);
    }

    [Fact]
    public async Task SubscribeToUnknownPlanCreatesNothing()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => CreateService().SubscribeAsync(UserName, "nope"));

        Assert.Empty(_site.Customers);
    }

    [Fact]
    public async Task SubscribeToPlanRequiringACardIsRejected()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(() => CreateService().SubscribeAsync(UserName, "test-card-only"));

        Assert.Empty(_site.Subscriptions);
    }

    [Fact]
    public async Task SubscribePassesOnMaxioValidationErrors()
    {
        _site.Intercept = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/customers.json"
            ? FakeMaxioSite.Errors("Email address: is invalid.")
            : null;

        var ex = await Assert.ThrowsAsync<BillingRejectedException>(() => CreateService().SubscribeAsync(UserName, "test-pro"));

        Assert.Equal("Email address: is invalid.", ex.Message);
    }

    [Fact]
    public async Task UnknownUserIsRefused()
    {
        await Assert.ThrowsAsync<SubscriberNotFoundException>(() => CreateService().SubscribeAsync("ghost@example.com", "test-pro"));
        await Assert.ThrowsAsync<SubscriberNotFoundException>(() => CreateService().ListSubscriptionsAsync("ghost@example.com"));

        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task ListSubscriptionsReturnsOnlyTheUsersOwnWithCurrentOnesFirst()
    {
        var service = CreateService();
        await service.SubscribeAsync("other@example.com", "test-pro");
        await service.SubscribeAsync(UserName, "test-basic");
        _site.Subscriptions[1]["state"] = "canceled";
        await service.SubscribeAsync(UserName, "test-pro");

        var subscriptions = await service.ListSubscriptionsAsync(UserName);

        Assert.Equal(new[] { ("test-pro", "active"), ("test-basic", "canceled") }, subscriptions.Select(s => (s.PlanHandle!, s.State)));
        Assert.NotNull(subscriptions[0].NextBillingDate);
        Assert.Null(subscriptions[1].NextBillingDate);
    }

    [Fact]
    public async Task ListSubscriptionsIsEmptyForAUserMaxioDoesNotKnow()
    {
        Assert.Empty(await CreateService().ListSubscriptionsAsync(UserName));
        Assert.Empty(_site.Customers);
    }

    [Fact]
    public async Task TransientReadFailuresAreRetried()
    {
        var calls = 0;
        _site.Intercept = r => r.RequestUri!.AbsolutePath.EndsWith("/products.json") && calls++ < 2
            ? new HttpResponseMessage(calls == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.BadGateway)
            : null;

        Assert.Equal(3, (await CreateService().ListPlansAsync()).Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 3)]
    public async Task MaxioFailuresAreReportedAsUnavailable(HttpStatusCode status, int expectedAttempts)
    {
        _site.Intercept = _ => new HttpResponseMessage(status);

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateService().ListPlansAsync());

        Assert.Equal(expectedAttempts, _site.Requests.Count);
    }
}
