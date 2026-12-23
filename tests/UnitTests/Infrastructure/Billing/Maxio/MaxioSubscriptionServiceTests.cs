using System.Net;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;
using Microsoft.eShopWeb.TestSupport.Maxio;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioSubscriptionServiceTests
{
    private static readonly Subscriber Jane = Subscriber.ForUser("jane.doe@example.com", "jane.doe@example.com");
    private static readonly PlanSelector Pro = PlanSelector.ByHandle("pro");
    private static readonly PlanSelector Basic = PlanSelector.ByHandle("basic");

    private readonly MaxioTestHost _host = new();

    private FakeMaxioApi Api => _host.Api;

    // ---- plans ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ListsThePlansOfTheConfiguredFamilyCheapestFirstWithTheSiteCurrency()
    {
        Api.AddProduct("legacy", "Legacy Plan", 100, archived: true);
        Api.AddProduct("other", "Other Family Plan", 500, family: "another-family");

        var plans = await _host.Service.ListPlansAsync();

        Assert.Equal(new[] { "basic", "pro" }, plans.Select(plan => plan.Handle));
        var pro = plans[1];
        Assert.Equal("Pro Plan", pro.Name);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal("USD", pro.Currency);
        Assert.Equal((1, "month"), (pro.Interval, pro.IntervalUnit));
        Assert.False(pro.PaymentMethodRequired);
    }

    [Fact]
    public async Task ReadsEveryPageOfALargeCatalog()
    {
        for (var i = 0; i < 450; i++)
        {
            Api.AddProduct($"bulk-{i}", $"Bulk {i}", 10_000 + i);
        }

        var plans = await _host.Service.ListPlansAsync();

        Assert.Equal(452, plans.Count);
        Assert.Equal(3, Api.CountRequests(HttpMethod.Get, "/products.json"));
    }

    [Fact]
    public async Task StillListsPlansWhenTheSiteCurrencyCannotBeRead()
    {
        Api.Intercept = request => request.Path == "/site.json" ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;

        var plans = await _host.Service.ListPlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.All(plans, plan => Assert.Null(plan.Currency));
    }

    [Fact]
    public async Task ReadsTheSiteCurrencyOnce()
    {
        await _host.Service.ListPlansAsync();
        await _host.Service.ListPlansAsync();

        Assert.Equal(1, Api.CountRequests(HttpMethod.Get, "/site.json"));
        Assert.Equal(2, Api.CountRequests(HttpMethod.Get, "/products.json"));
    }

    [Fact]
    public async Task AnUnknownProductFamilyIsAConfigurationProblem()
    {
        var host = new MaxioTestHost(options: new MaxioOptions { ApiKey = FakeMaxioApi.ApiKey, BaseUrl = FakeMaxioApi.BaseUrl, ProductFamilyHandle = "does-not-exist" });

        await Assert.ThrowsAsync<BillingConfigurationException>(() => host.Service.ListPlansAsync());
    }

    // ---- subscribe -----------------------------------------------------------------------------------------

    [Fact]
    public async Task SubscribingCreatesTheCustomerAndAnInvoicedSubscription()
    {
        var result = await _host.Service.SubscribeAsync(Jane, Pro);

        Assert.True(result.Created);
        Assert.Equal("active", result.Subscription.State);
        Assert.True(result.Subscription.IsOngoing);
        Assert.Equal(("pro", "Pro Plan"), (result.Subscription.PlanHandle, result.Subscription.PlanName));
        Assert.Equal((29900L, "USD"), (result.Subscription.PriceInCents, result.Subscription.Currency));
        Assert.Equal(DateTimeOffset.Parse("2027-01-23T15:40:14+05:00"), result.Subscription.NextBillingAt);

        var customer = Assert.Single(Api.Customers);
        Assert.Equal("eshoponweb-buyer:jane.doe@example.com", (string?)customer["reference"]);
        Assert.Equal(("Jane", "Doe", "jane.doe@example.com"), ((string?)customer["first_name"], (string?)customer["last_name"], (string?)customer["email"]));

        var create = Api.Requests.Single(request => request.Method == HttpMethod.Post && request.Path == "/subscriptions.json").Json!["subscription"]!;
        Assert.Equal("pro", (string?)create["product_handle"]);
        Assert.Null(create["product_id"]);
        Assert.Equal(customer["id"]!.GetValue<long>(), create["customer_id"]!.GetValue<long>());
        Assert.Equal("remittance", (string?)create["payment_collection_method"]);
        Assert.Equal($"eshoponweb-sub:{customer["id"]}:pro:0", (string?)create["reference"]);
    }

    [Fact]
    public async Task RepeatingTheRequestReturnsTheSameSubscriptionWithoutCreatingAnything()
    {
        var first = await _host.Service.SubscribeAsync(Jane, Pro);
        var second = await _host.Service.SubscribeAsync(Jane, Pro);
        var third = await _host.Service.SubscribeAsync(Subscriber.ForUser("Jane.Doe@Example.com", null), PlanSelector.ByHandle("PRO"));

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.False(third.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(first.Subscription.Id, third.Subscription.Id);
        Assert.Single(Api.Customers);
        Assert.Single(Api.Subscriptions);
        Assert.Equal(1, Api.CountRequests(HttpMethod.Post, "/customers.json"));
        Assert.Equal(1, Api.CountRequests(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task ADoubleClickCreatesOneCustomerAndOneSubscription()
    {
        Api.WriteLatency = TimeSpan.FromMilliseconds(20);

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => _host.Service.SubscribeAsync(Jane, Pro))));

        Assert.Single(Api.Customers);
        Assert.Single(Api.Subscriptions);
        Assert.Single(results, result => result.Created);
        Assert.Single(results.Select(result => result.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task ApplicationInstancesRacingEachOtherStillCreateOneCustomerAndOneSubscription()
    {
        // No lock is shared between instances; Maxio's unique references are what holds the line.
        Api.WriteLatency = TimeSpan.FromMilliseconds(40);
        var instances = Enumerable.Range(0, 6).Select(_ => new MaxioTestHost(Api)).ToList();

        var results = await Task.WhenAll(instances.Select(instance => Task.Run(() => instance.Service.SubscribeAsync(Jane, Pro))));

        Assert.Single(Api.Customers);
        Assert.Single(Api.Subscriptions);
        Assert.Single(results, result => result.Created);
        Assert.Single(results.Select(result => result.Subscription.Id).Distinct());
        Assert.True(Api.CountRequests(HttpMethod.Post, "/subscriptions.json") > 1, "the race was not exercised");
    }

    [Fact]
    public async Task DifferentShoppersAndDifferentPlansAreIndependent()
    {
        var john = Subscriber.ForUser("john@example.com", "john@example.com");

        var janePro = await _host.Service.SubscribeAsync(Jane, Pro);
        var janeBasic = await _host.Service.SubscribeAsync(Jane, Basic);
        var johnPro = await _host.Service.SubscribeAsync(john, Pro);

        Assert.All(new[] { janePro, janeBasic, johnPro }, result => Assert.True(result.Created));
        Assert.Equal(2, Api.Customers.Count);
        Assert.Equal(3, Api.Subscriptions.Count);
        Assert.Equal(new[] { "basic", "pro" }, (await _host.Service.ListSubscriptionsAsync(Jane)).Select(subscription => subscription.PlanHandle).Order());
        Assert.Equal(new[] { "pro" }, (await _host.Service.ListSubscriptionsAsync(john)).Select(subscription => subscription.PlanHandle));
    }

    [Fact]
    public async Task AShopperWhoCancelledCanSubscribeAgain()
    {
        var first = await _host.Service.SubscribeAsync(Jane, Pro);
        Api.Cancel(first.Subscription.Id);

        var second = await _host.Service.SubscribeAsync(Jane, Pro);
        var again = await _host.Service.SubscribeAsync(Jane, Pro);
        Api.Cancel(second.Subscription.Id);
        var third = await _host.Service.SubscribeAsync(Jane, Pro);

        Assert.True(second.Created);
        Assert.False(again.Created);
        Assert.True(third.Created);
        Assert.Equal(3, Api.Subscriptions.Select(subscription => (string?)subscription["reference"]).Distinct().Count());

        var listed = await _host.Service.ListSubscriptionsAsync(Jane);
        var ended = listed.Single(subscription => subscription.Id == first.Subscription.Id);
        Assert.Equal("canceled", ended.State);
        Assert.False(ended.IsOngoing);
        Assert.Null(ended.NextBillingAt);
        Assert.NotNull(ended.CanceledAt);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("unpaid")]
    [InlineData("on_hold")]
    [InlineData("trialing")]
    [InlineData("a_state_added_later")]
    public async Task ASubscriptionThatHasNotEndedIsNeverDuplicated(string state)
    {
        var first = await _host.Service.SubscribeAsync(Jane, Pro);
        Api.SetState(first.Subscription.Id, state);

        var second = await _host.Service.SubscribeAsync(Jane, Pro);

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(state, second.Subscription.State);
        Assert.Single(Api.Subscriptions);
    }

    [Fact]
    public async Task APlanCanBeChosenByIdAndAPlanWithoutHandleIsSentByProductId()
    {
        var handleless = Api.AddProduct(null, "No Handle Plan", 700);
        var id = handleless["id"]!.GetValue<long>();

        var result = await _host.Service.SubscribeAsync(Jane, PlanSelector.ById(id));
        var repeat = await _host.Service.SubscribeAsync(Jane, PlanSelector.ById(id));

        Assert.True(result.Created);
        Assert.False(repeat.Created);
        var create = Api.Requests.Single(request => request.Method == HttpMethod.Post && request.Path == "/subscriptions.json").Json!["subscription"]!;
        Assert.Null(create["product_handle"]);
        Assert.Equal(id, create["product_id"]!.GetValue<long>());
        Assert.EndsWith($":id-{id}:0", (string?)create["reference"]);
    }

    [Fact]
    public async Task APlanOutsideTheConfiguredCatalogCannotBeSubscribedTo()
    {
        Api.AddProduct("other", "Other Family Plan", 500, family: "another-family");
        Api.AddProduct("legacy", "Legacy Plan", 100, archived: true);

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _host.Service.SubscribeAsync(Jane, PlanSelector.ByHandle("other")));
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _host.Service.SubscribeAsync(Jane, PlanSelector.ByHandle("legacy")));
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _host.Service.SubscribeAsync(Jane, PlanSelector.ByHandle("missing")));
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _host.Service.SubscribeAsync(Jane, PlanSelector.ById(999_999)));

        Assert.Empty(Api.Customers);
        Assert.Equal(0, Api.Requests.Count(request => request.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task ARefusalByMaxioIsReportedWithItsReasons()
    {
        Api.AddProduct("card-only", "Card Only Plan", 4200, requireCreditCard: true);

        var exception = await Assert.ThrowsAsync<SubscriptionRejectedException>(() => _host.Service.SubscribeAsync(Jane, PlanSelector.ByHandle("card-only")));

        Assert.Equal(new[] { "No payment method was on file for the $42.00 balance" }, exception.Errors);
        Assert.Empty(Api.Subscriptions);
    }

    [Fact]
    public async Task ASubscriptionCreatedDespiteALostResponseIsReportedNotDuplicated()
    {
        Api.FailAfterProcessing = request =>
            request.Method == HttpMethod.Post && request.Path == "/subscriptions.json" ? new HttpRequestException("connection reset") : null;

        var result = await _host.Service.SubscribeAsync(Jane, Pro);

        Assert.True(result.Created);
        Assert.Equal(Assert.Single(Api.Subscriptions)["id"]!.GetValue<long>(), result.Subscription.Id);

        Api.FailAfterProcessing = null;
        Assert.False((await _host.Service.SubscribeAsync(Jane, Pro)).Created);
        Assert.Single(Api.Subscriptions);
    }

    [Fact]
    public async Task AFailedWriteThatDidNotLandIsReportedAsUnavailableAndIsSafeToRetry()
    {
        Api.Intercept = request =>
            request.Method == HttpMethod.Post && request.Path == "/subscriptions.json" ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _host.Service.SubscribeAsync(Jane, Pro));
        Assert.Empty(Api.Subscriptions);

        Api.Intercept = null;
        var retry = await _host.Service.SubscribeAsync(Jane, Pro);

        Assert.True(retry.Created);
        Assert.Single(Api.Customers);
        Assert.Single(Api.Subscriptions);
    }

    // ---- failures ------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnOutageIsReportedAsUnavailableWithTheRetryHint()
    {
        Api.Intercept = _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return response;
        };

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(() => _host.Service.SubscribeAsync(Jane, Pro));
        Assert.Equal(TimeSpan.FromSeconds(7), exception.RetryAfter);

        Api.Intercept = null;
        Api.FailAfterProcessing = _ => new HttpRequestException("no route to host");
        await Assert.ThrowsAsync<BillingUnavailableException>(() => _host.Service.ListSubscriptionsAsync(Jane));
        await Assert.ThrowsAsync<BillingUnavailableException>(() => _host.Service.ListPlansAsync());
    }

    [Fact]
    public async Task RejectedCredentialsAreAProviderErrorThatDoesNotLeakTheKey()
    {
        var host = new MaxioTestHost(options: new MaxioOptions { ApiKey = "wrong-key", BaseUrl = FakeMaxioApi.BaseUrl, ProductFamilyHandle = FakeMaxioApi.FamilyHandle });

        var exception = await Assert.ThrowsAsync<BillingProviderException>(() => host.Service.ListPlansAsync());

        Assert.DoesNotContain("wrong-key", exception.ToString());
    }

    [Fact]
    public async Task MissingConfigurationIsReportedBeforeAnyRequestIsMade()
    {
        var host = new MaxioTestHost(options: new MaxioOptions { ApiKey = "", Subdomain = "", ProductFamilyHandle = "" });

        await Assert.ThrowsAsync<BillingConfigurationException>(() => host.Service.ListPlansAsync());
        await Assert.ThrowsAsync<BillingConfigurationException>(() => host.Service.SubscribeAsync(Jane, Pro));
        await Assert.ThrowsAsync<BillingConfigurationException>(() => host.Service.ListSubscriptionsAsync(Jane));

        Assert.Empty(host.Api.Requests);
    }

    // ---- my subscriptions ----------------------------------------------------------------------------------

    [Fact]
    public async Task ListingForAShopperWhoNeverSubscribedIsEmptyAndCreatesNothing()
    {
        var subscriptions = await _host.Service.ListSubscriptionsAsync(Jane);

        Assert.Empty(subscriptions);
        Assert.Empty(Api.Customers);
        Assert.Equal(0, Api.Requests.Count(request => request.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task ListingShowsOnlySubscriptionsOfTheConfiguredFamilyNewestFirst()
    {
        var otherFamily = new MaxioTestHost(Api, new MaxioOptions { ApiKey = FakeMaxioApi.ApiKey, BaseUrl = FakeMaxioApi.BaseUrl, ProductFamilyHandle = "another-family" });
        Api.AddProduct("other", "Other Family Plan", 500, family: "another-family");

        var basic = await _host.Service.SubscribeAsync(Jane, Basic);
        var pro = await _host.Service.SubscribeAsync(Jane, Pro);
        await otherFamily.Service.SubscribeAsync(Jane, PlanSelector.ByHandle("other"));

        var subscriptions = await _host.Service.ListSubscriptionsAsync(Jane);

        Assert.Equal(new[] { pro.Subscription.Id, basic.Subscription.Id }, subscriptions.Select(subscription => subscription.Id));
        Assert.Equal(new[] { "other" }, (await otherFamily.Service.ListSubscriptionsAsync(Jane)).Select(subscription => subscription.PlanHandle));
    }

    [Fact]
    public async Task RefusesAListingThatWasNotNarrowedToTheShopper()
    {
        var john = Subscriber.ForUser("john@example.com", "john@example.com");
        await _host.Service.SubscribeAsync(john, Pro);
        await _host.Service.SubscribeAsync(Jane, Basic);
        var johnsCustomerId = Api.Customers.Single(customer => ((string?)customer["reference"])!.Contains("john"))["id"]!.GetValue<long>();
        var everything = "[" + string.Join(",", Api.Subscriptions.Select(subscription => $"{{\"subscription\":{subscription.ToJsonString()}}}")) + "]";

        // A server that ignores the customer_id filter must not leak other shoppers' subscriptions.
        Api.Intercept = request => request.Method == HttpMethod.Get && request.Path == "/subscriptions.json"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(everything) }
            : null;

        await Assert.ThrowsAsync<BillingProviderException>(() => _host.Service.ListSubscriptionsAsync(Jane));
        await Assert.ThrowsAsync<BillingProviderException>(() => _host.Service.SubscribeAsync(Jane, Pro));
        Assert.DoesNotContain(Api.Subscriptions, subscription =>
            subscription["customer"]!["id"]!.GetValue<long>() != johnsCustomerId && (string?)subscription["product"]!["handle"] == "pro");
    }
}
