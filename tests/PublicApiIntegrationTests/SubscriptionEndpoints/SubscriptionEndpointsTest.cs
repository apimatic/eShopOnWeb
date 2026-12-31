using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string route)
    {
        using var app = new BillingApp();
        var request = new HttpRequestMessage(new HttpMethod(method), route);
        if (method == "POST")
        {
            request.Content = new StringContent("""{"planHandle":"test-pro"}""", Encoding.UTF8, "application/json");
        }

        var response = await app.CreateClient(authenticated: false).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, app.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsCurrentPlansOfTheConfiguredFamily()
    {
        using var app = new BillingApp();

        var response = await app.CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await BillingApp.ReadJsonAsync(response);
        var plans = body.GetProperty("plans").EnumerateArray().ToList();
        CollectionAssert.AreEqual(new[] { "test-basic", "test-pro" },
            plans.Select(p => p.GetProperty("handle").GetString()).ToArray());
        Assert.AreEqual(299.00m, plans[1].GetProperty("price").GetDecimal());
        Assert.AreEqual("month", plans[1].GetProperty("intervalUnit").GetString());
        Assert.IsFalse(body.GetProperty("isTruncated").GetBoolean());
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscriptionInTheAccount()
    {
        using var app = new BillingApp();
        var client = app.CreateClient();

        var response = await BillingApp.SubscribeAsync(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscription = (await BillingApp.ReadJsonAsync(response)).GetProperty("subscription");
        Assert.AreEqual("test-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299.00m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T00:00:00Z"),
            subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
        Assert.AreEqual("demouser@microsoft.com", app.Maxio.Customers.Keys.Single());

        var mine = await BillingApp.ReadJsonAsync(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(subscription.GetProperty("id").GetInt32(),
            mine.GetProperty("subscriptions")[0].GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task RepeatingASubscribeReturnsTheExistingSubscription()
    {
        using var app = new BillingApp();
        var client = app.CreateClient();
        await BillingApp.SubscribeAsync(client, "test-pro");

        var response = await BillingApp.SubscribeAsync(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue((await BillingApp.ReadJsonAsync(response)).GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual(1, app.Maxio.CustomerCreates);
        Assert.AreEqual(1, app.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ADoubleClickCreatesOneCustomerAndOneSubscription()
    {
        using var app = new BillingApp();
        var client = app.CreateClient();
        app.Maxio.HoldCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = BillingApp.SubscribeAsync(client, "test-pro");
        await app.Maxio.CreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var second = await BillingApp.SubscribeAsync(client, "test-pro");
        app.Maxio.HoldCreate.SetResult();

        Assert.AreEqual(HttpStatusCode.Conflict, second.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(1, app.Maxio.CustomerCreates);
        Assert.AreEqual(1, app.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task RefusesASecondPlanWhileSubscribed()
    {
        using var app = new BillingApp();
        var client = app.CreateClient();
        await BillingApp.SubscribeAsync(client, "test-pro");

        var response = await BillingApp.SubscribeAsync(client, "test-basic");

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual(1, app.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task AllowsSubscribingAgainAfterCancellation()
    {
        using var app = new BillingApp();
        var client = app.CreateClient();
        await BillingApp.SubscribeAsync(client, "test-pro");
        app.Maxio.Subscriptions.Single().State = "canceled";

        var response = await BillingApp.SubscribeAsync(client, "test-basic");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, app.Maxio.CustomerCreates);
        Assert.AreEqual(2, app.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    [DataRow("""{"planHandle":"test-retired"}""")]
    [DataRow("""{"planHandle":"nope"}""")]
    [DataRow("""{}""")]
    [DataRow("""not json""")]
    public async Task RejectsAPlanThatIsNotOfferedWithoutWriting(string body)
    {
        using var app = new BillingApp();

        var response = await app.CreateClient().PostAsync("api/subscriptions",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, app.Maxio.CustomerCreates);
        Assert.AreEqual(0, app.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task PassesOnWhyTheProviderRejectedAndAllowsARetry()
    {
        using var app = new BillingApp();
        var client = app.CreateClient();
        app.Maxio.OnCreateSubscription = Fault.Respond422;

        var rejected = await BillingApp.SubscribeAsync(client, "test-pro");
        app.Maxio.OnCreateSubscription = Fault.None;
        var retried = await BillingApp.SubscribeAsync(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "A payment method is required.");
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
    }

    [TestMethod]
    public async Task FindsASubscriptionThatLandedBeforeTheConnectionDropped()
    {
        using var app = new BillingApp();
        app.Maxio.OnCreateSubscription = Fault.DropAfterApplying;

        var response = await BillingApp.SubscribeAsync(app.CreateClient(), "test-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, app.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task FindsACustomerThatLandedBeforeTheConnectionDropped()
    {
        using var app = new BillingApp();
        app.Maxio.OnCreateCustomer = Fault.DropAfterApplying;

        var response = await BillingApp.SubscribeAsync(app.CreateClient(), "test-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, app.Maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task HoldsBackASecondCreateWhileTheOutcomeIsUnknown()
    {
        using var app = new BillingApp();
        var client = app.CreateClient();
        app.Maxio.OnCreateSubscription = Fault.DropWithoutApplying;

        var failed = await BillingApp.SubscribeAsync(client, "test-pro");
        app.Maxio.OnCreateSubscription = Fault.None;
        var tooSoon = await BillingApp.SubscribeAsync(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        StringAssert.Contains(await failed.Content.ReadAsStringAsync(), "not yet known");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, tooSoon.StatusCode);
        Assert.AreEqual(1, app.Maxio.SubscriptionCreates);

        app.Clock.Offset = TimeSpan.FromMinutes(2);
        var later = await BillingApp.SubscribeAsync(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.Created, later.StatusCode);
        Assert.AreEqual(2, app.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task NeverResendsACreate()
    {
        using var app = new BillingApp();
        // 503 is a status the SDK would otherwise resend even for a POST.
        app.Maxio.OnCreateSubscription = Fault.Respond503;

        var response = await BillingApp.SubscribeAsync(app.CreateClient(), "test-pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(1, app.Maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ReadingSubscriptionsCreatesNothing()
    {
        using var app = new BillingApp();

        var response = await app.CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await BillingApp.ReadJsonAsync(response)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, app.Maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task RefusesASecondClaimWithTheSameKey()
    {
        using var app = new BillingApp();
        var claims = app.Services.GetRequiredService<ISubscriptionClaimStore>();

        var first = await claims.TryAddAsync(new SubscriptionClaim("key", "a", DateTimeOffset.UtcNow), CancellationToken.None);
        var second = await claims.TryAddAsync(new SubscriptionClaim("key", "b", DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.IsTrue(first);
        Assert.IsFalse(second);
    }

    [TestMethod]
    public async Task OnlyOneOfManySimultaneousClaimsWins()
    {
        using var app = new BillingApp();
        var claims = app.Services.GetRequiredService<ISubscriptionClaimStore>();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() =>
            claims.TryAddAsync(new SubscriptionClaim("key", $"{i}", DateTimeOffset.UtcNow), CancellationToken.None))));

        Assert.AreEqual(1, results.Count(won => won));
    }

    [TestMethod]
    public async Task DerivesTheApiAddressFromTheSubdomain()
    {
        using var app = new BillingApp();

        await app.CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual("https://test-site.chargify.com", app.Maxio.Requests.Single().Uri.GetLeftPart(UriPartial.Authority));
    }

    [TestMethod]
    public async Task UsesTheConfiguredBaseUrlAsGiven()
    {
        using var app = new BillingApp(new() { ["Maxio:BaseUrl"] = "http://billing.test:8123/maxio" });

        await app.CreateClient().GetAsync("api/subscription-plans");

        StringAssert.StartsWith(app.Maxio.Requests.Single().Uri.AbsoluteUri,
            "http://billing.test:8123/maxio/product_families/");
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:ProductFamilyHandle")]
    [DataRow("Maxio:Subdomain")]
    public void RefusesToStartWithoutARequiredSetting(string key)
    {
        using var app = new BillingApp(new() { [key] = " " });

        var exception = Assert.ThrowsException<OptionsValidationException>(() => app.CreateClient());

        StringAssert.Contains(exception.Message, key);
    }
}
