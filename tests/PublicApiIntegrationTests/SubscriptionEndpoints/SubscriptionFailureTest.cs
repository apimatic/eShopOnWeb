using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>What happens when Maxio fails, above all when it fails after having done the work.</summary>
[TestClass]
public class SubscriptionFailureTest
{
    private const string Customers = "/customers.json";
    private const string Subscriptions = "/subscriptions.json";

    [TestMethod]
    [DataRow(Customers)]
    [DataRow(Subscriptions)]
    public async Task ReportsSuccessWhenTheResponseWasLostButTheWriteLanded(string path)
    {
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.After = request => LoseResponse(request, path);

        var response = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        AssertOneOfEach(api.Maxio);
    }

    [TestMethod]
    [DataRow(Customers, false)]
    [DataRow(Subscriptions, false)]
    [DataRow(Customers, true)]
    [DataRow(Subscriptions, true)]
    public async Task SettlesAnUnknownOutcomeOnTheNextRequestWithoutWritingAgain(string path, bool leaseExpired)
    {
        using var api = await SubscriptionApi.StartAsync(claimLease: leaseExpired ? TimeSpan.FromMilliseconds(1) : null);
        var down = false;
        api.Maxio.After = request =>
        {
            if (IsPost(request, path))
            {
                down = true;
                throw new HttpRequestException("connection reset");
            }
        };
        api.Maxio.Before = _ => down ? new HttpResponseMessage(HttpStatusCode.NotFound) : null;

        var first = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode);
        Assert.AreEqual(BillingClaimStatus.Unknown, OpenClaim(api)!.Status);

        down = false;
        api.Maxio.After = _ => { };
        await Task.Delay(20);
        var second = await api.SubscribeAsync("pro");

        Assert.IsTrue(second.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created, second.StatusCode.ToString());
        AssertOneOfEach(api.Maxio);
    }

    [TestMethod]
    public async Task SettlesAnUnknownOutcomeWhenTheAccountIsViewed()
    {
        using var api = await SubscriptionApi.StartAsync();
        var lookupsFail = false;
        api.Maxio.After = request =>
        {
            lookupsFail |= IsPost(request, Subscriptions);
            LoseResponse(request, Subscriptions);
        };
        api.Maxio.Before = request => lookupsFail && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json")
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : null;
        Assert.AreEqual(HttpStatusCode.Accepted, (await api.SubscribeAsync("pro")).StatusCode);

        var body = await (await api.Client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync();

        StringAssert.Contains(body, "\"state\":\"active\"");
        Assert.IsNull(OpenClaim(api));
    }

    [TestMethod]
    public async Task SendsAgainOnlyAfterTheLeaseWhenTheWriteNeverLanded()
    {
        using var api = await SubscriptionApi.StartAsync(claimLease: TimeSpan.FromSeconds(1));
        api.Maxio.Before = request => IsPost(request, Subscriptions) ? throw new HttpRequestException("connection reset") : null;
        Assert.AreEqual(HttpStatusCode.Accepted, (await api.SubscribeAsync("pro")).StatusCode);
        api.Maxio.Before = _ => null;

        Assert.AreEqual(HttpStatusCode.Accepted, (await api.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(1, api.Maxio.SubscriptionPosts);

        await Task.Delay(1100);
        Assert.AreEqual(HttpStatusCode.Created, (await api.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(1, api.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.InternalServerError)]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    public async Task NeverSendsAFailedCreateTwice(HttpStatusCode status)
    {
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.Before = request => IsPost(request, Subscriptions) ? new HttpResponseMessage(status) : null;

        var response = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual(1, api.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task TreatsAnUnreadableSuccessAsUnknownNotAsFailure()
    {
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.Before = request => IsPost(request, Subscriptions) ? FakeMaxio.Json(HttpStatusCode.Created, "{\"subscription\":\"?\"}") : null;

        Assert.AreEqual(HttpStatusCode.Accepted, (await api.SubscribeAsync("pro")).StatusCode);
    }

    [TestMethod]
    public async Task PassesOnARejectionAndLetsTheShopperTryAgain()
    {
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.Before = request => IsPost(request, Subscriptions)
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"A payment profile is required.\"]}") : null;

        var rejected = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "A payment profile is required.");

        api.Maxio.Before = _ => null;
        Assert.AreEqual(HttpStatusCode.Created, (await api.SubscribeAsync("pro")).StatusCode);
    }

    [TestMethod]
    public async Task AdoptsACustomerSomebodyElseCreatedInTheMeantime()
    {
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.Before = request =>
        {
            if (!IsPost(request, Customers))
            {
                return null;
            }
            api.Maxio.Customers.Add(new() { ["id"] = 55, ["reference"] = api.CustomerReference });
            return FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Reference: must be unique - that value has been taken.\"]}");
        };

        Assert.AreEqual(HttpStatusCode.Created, (await api.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(55, (int?)api.Maxio.Subscriptions.Single()["customer_id"]);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.NotFound, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable)]
    public async Task HidesProviderFailuresBehindOurOwnStatuses(HttpStatusCode provider, HttpStatusCode expected)
    {
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.Before = _ => new HttpResponseMessage(provider) { Content = new StringContent("<html>secret detail</html>") };

        var response = await api.Client.GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("maxio", StringComparison.OrdinalIgnoreCase) || body.Contains("secret"), body);
    }

    [TestMethod]
    public async Task DoesNotCreateACustomerWhenTheLookupFails()
    {
        using var api = await SubscriptionApi.StartAsync();
        api.Maxio.Before = request => request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json")
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await api.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(0, api.Maxio.CustomerPosts);
    }

    private static bool IsPost(HttpRequestMessage request, string path) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith(path);

    private static void LoseResponse(HttpRequestMessage request, string path)
    {
        if (IsPost(request, path))
        {
            throw new HttpRequestException("connection reset");
        }
    }

    private static void AssertOneOfEach(FakeMaxio maxio)
    {
        Assert.AreEqual(1, maxio.CustomerPosts);
        Assert.AreEqual(1, maxio.SubscriptionPosts);
        Assert.AreEqual(1, maxio.Customers.Count);
        Assert.AreEqual(1, maxio.Subscriptions.Count);
    }

    private static BillingClaim? OpenClaim(SubscriptionApi api)
    {
        using var scope = api.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<CatalogContext>().BillingClaims
            .SingleOrDefault(c => c.CustomerReference == api.CustomerReference && c.Status != BillingClaimStatus.Completed);
    }
}
