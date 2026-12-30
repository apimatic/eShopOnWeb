using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>PublicApi host whose Maxio SDK client talks to <see cref="FakeMaxio"/> instead of the network.</summary>
public sealed class MaxioApiFactory : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }

    public HttpClient ClientFor(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}

[TestClass]
public class SubscriptionEndpointsTests
{
    private static StringContent PlanBody(string? handle) =>
        new(handle is null ? "{}" : $"{{\"planHandle\":\"{handle}\"}}", Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        using var factory = new MaxioApiFactory();
        var client = factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", PlanBody("pro"))).StatusCode);
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamily()
    {
        using var factory = new MaxioApiFactory();
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;

        CollectionAssert.AreEquivalent(new[] { "pro", "basic" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, model.Plans.Single(p => p.Handle == "pro").Price);
        Assert.IsFalse(model.Truncated);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionWithInvoiceCollection()
    {
        using var factory = new MaxioApiFactory();
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", PlanBody("pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsTrue(model.Created);
        Assert.AreEqual("pro", model.Subscription.PlanHandle);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.IsTrue(model.Subscription.IsActive);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.IsNotNull(model.Subscription.NextBillingAt);

        var customer = factory.Maxio.Customers.Values.Single();
        StringAssert.StartsWith(customer.Reference, "eshop-user-");
        Assert.AreEqual("demouser@microsoft.com", customer.Email);
        StringAssert.Contains(factory.Maxio.CreateSubscriptionBodies.Single(), "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task ConcurrentAndRepeatedSubscribesCreateOneSubscription()
    {
        using var factory = new MaxioApiFactory();
        factory.Maxio.CreateSubscriptionDelay = TimeSpan.FromMilliseconds(300);
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(
            client.PostAsync("api/subscriptions", PlanBody("pro")),
            client.PostAsync("api/subscriptions", PlanBody("pro")));
        var third = await client.PostAsync("api/subscriptions", PlanBody("pro"));

        foreach (var r in responses.Append(third))
        {
            Assert.IsTrue(r.IsSuccessStatusCode, $"unexpected {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        }

        var ids = await Task.WhenAll(responses.Append(third).Select(async r =>
            (await r.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription.SubscriptionId));
        Assert.AreEqual(1, ids.Distinct().Count());
        Assert.AreEqual(1, factory.Maxio.CreateCustomerCalls);
        Assert.AreEqual(1, factory.Maxio.CreateSubscriptionCalls);
        Assert.AreEqual(1, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task DroppedConnectionAfterProviderCommittedIsReportedAsSuccess()
    {
        using var factory = new MaxioApiFactory();
        factory.Maxio.DropConnectionAfterCreateSubscription = true;
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", PlanBody("basic"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreEqual("basic", model.Subscription.PlanHandle);
        Assert.AreEqual(1, factory.Maxio.CreateSubscriptionCalls); // POST is never resent
        Assert.AreEqual(1, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task SubscribeRejectsPlansOutsideTheCatalog()
    {
        using var factory = new MaxioApiFactory();
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", PlanBody("not-offered"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", PlanBody(null))).StatusCode);
        Assert.AreEqual(0, factory.Maxio.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task ProviderValidationErrorsAreSurfacedAs422()
    {
        using var factory = new MaxioApiFactory();
        factory.Maxio.CreateSubscriptionFailure = (HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"No payment method was on file for the $299.00 balance\"]}");
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", PlanBody("pro"));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method was on file");
    }

    [TestMethod]
    public async Task ProviderServerErrorsAreSurfacedAs502WithoutLeakingDetails()
    {
        using var factory = new MaxioApiFactory();
        factory.Maxio.CreateSubscriptionFailure = (HttpStatusCode.InternalServerError, "{\"internal\":\"stack trace\"}");
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", PlanBody("pro"));
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse(body.Contains("stack trace"));
        Assert.IsFalse(body.Contains("MaxioAdvancedBilling"));
        Assert.AreEqual(1, factory.Maxio.CreateSubscriptionCalls); // a POST is not resent on 500
    }

    [TestMethod]
    public async Task MySubscriptionsListsOnlyTheCallersSubscriptionsInTheFamily()
    {
        using var factory = new MaxioApiFactory();
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var empty = (await (await client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(0, empty.Subscriptions.Count);
        Assert.AreEqual(0, factory.Maxio.CreateCustomerCalls); // reading never creates a customer

        await client.PostAsync("api/subscriptions", PlanBody("pro"));
        var mine = factory.Maxio.Customers.Values.Single();
        factory.Maxio.AddSubscription(mine.Id, "outside-family-plan");
        var other = factory.Maxio.AddCustomer("eshop-user-someone-else");
        factory.Maxio.AddSubscription(other.Id, "basic");

        var list = (await (await client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(1, list.Subscriptions.Count);
        Assert.AreEqual("pro", list.Subscriptions[0].PlanHandle);
    }

    [TestMethod]
    public async Task SwitchMovesSubscriptionToTheNewPlanAndIsRepeatable()
    {
        using var factory = new MaxioApiFactory();
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());
        var created = (await (await client.PostAsync("api/subscriptions", PlanBody("pro"))).Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        var id = created.Subscription.SubscriptionId;

        var first = await client.PostAsync($"api/subscriptions/{id}/switch", PlanBody("basic"));
        var second = await client.PostAsync($"api/subscriptions/{id}/switch", PlanBody("basic"));

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual("basic", (await second.Content.ReadAsStringAsync()).FromJson<SubscriptionResponse>()!.Subscription.PlanHandle);
        Assert.AreEqual("basic", factory.Maxio.Subscriptions[id].ProductHandle);
        Assert.AreEqual(1, factory.Maxio.UpdateSubscriptionCalls);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync($"api/subscriptions/{id}/switch", PlanBody("not-offered"))).StatusCode);
    }

    [TestMethod]
    public async Task CancelEndsTheSubscriptionAndIsRepeatable()
    {
        using var factory = new MaxioApiFactory();
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());
        var created = (await (await client.PostAsync("api/subscriptions", PlanBody("pro"))).Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        var id = created.Subscription.SubscriptionId;

        var responses = await Task.WhenAll(
            client.PostAsync($"api/subscriptions/{id}/cancel", null),
            client.PostAsync($"api/subscriptions/{id}/cancel", null));

        foreach (var r in responses)
        {
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
            var model = (await r.Content.ReadAsStringAsync()).FromJson<SubscriptionResponse>()!;
            Assert.AreEqual("canceled", model.Subscription.State);
            Assert.IsFalse(model.Subscription.IsActive);
        }

        Assert.AreEqual(1, factory.Maxio.CancelSubscriptionCalls);
        Assert.AreEqual(HttpStatusCode.Conflict, (await client.PostAsync($"api/subscriptions/{id}/switch", PlanBody("basic"))).StatusCode);
    }

    [TestMethod]
    public async Task SwitchAndCancelRefuseSubscriptionsTheCallerDoesNotOwn()
    {
        using var factory = new MaxioApiFactory();
        var other = factory.Maxio.AddCustomer("eshop-user-someone-else");
        var theirs = factory.Maxio.AddSubscription(other.Id, "pro");
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());
        await client.PostAsync("api/subscriptions", PlanBody("basic")); // the caller has a customer of their own

        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsync($"api/subscriptions/{theirs.Id}/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsync($"api/subscriptions/{theirs.Id}/switch", PlanBody("basic"))).StatusCode);
        Assert.AreEqual("active", theirs.State);
        Assert.AreEqual("pro", theirs.ProductHandle);
        Assert.AreEqual(0, factory.Maxio.CancelSubscriptionCalls + factory.Maxio.UpdateSubscriptionCalls);
    }

    [TestMethod]
    public async Task UsesTheConfiguredBaseUrlOverride()
    {
        using var factory = new MaxioApiFactory();
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        (await client.GetAsync("api/subscription-plans")).EnsureSuccessStatusCode();

        var uri = factory.Maxio.Uris.Single();
        Assert.AreEqual("maxio.test.invalid", uri.Host); // Maxio:BaseUrl from appsettings.test.json, used verbatim
        Assert.AreEqual("https", uri.Scheme);
    }
}
