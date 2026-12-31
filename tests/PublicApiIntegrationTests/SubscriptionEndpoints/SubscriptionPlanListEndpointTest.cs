using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionPlanListEndpointTest
{
    private readonly FakeMaxio _maxio = new();

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        using var api = new SubscriptionApi(_maxio);
        var client = api.CreateClientFor(null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ReturnsPlansOfConfiguredFamily()
    {
        using var api = new SubscriptionApi(_maxio);

        var plans = await GetPlansAsync(api);

        Assert.IsFalse(plans.IsTruncated);
        CollectionAssert.AreEqual(new[] { "pro", "basic" }, plans.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var basic = plans.SubscriptionPlans[1];
        Assert.AreEqual("Basic Plan", basic.Name);
        Assert.AreEqual(29.50m, basic.Price);
        Assert.AreEqual("EUR", basic.Currency);
        Assert.AreEqual(1, basic.Interval);
        Assert.AreEqual("month", basic.IntervalUnit);
    }

    [TestMethod]
    public async Task DoesNotOfferArchivedProductsOrProductsWithoutHandle()
    {
        var archived = FakeMaxio.Product(3, "old", "Old", 100);
        archived["archived_at"] = "2020-01-01T00:00:00Z";
        _maxio.Products.Add(archived);
        _maxio.Products.Add(FakeMaxio.Product(4, null, "No handle", 100));
        using var api = new SubscriptionApi(_maxio);

        var plans = await GetPlansAsync(api);

        CollectionAssert.AreEqual(new[] { "pro", "basic" }, plans.SubscriptionPlans.Select(p => p.Handle).ToArray());
    }

    [TestMethod]
    public async Task ReadsEveryPage()
    {
        _maxio.Products.AddRange(Enumerable.Range(10, 248).Select(i => FakeMaxio.Product(i, $"plan-{i}", $"Plan {i}", i)));
        using var api = new SubscriptionApi(_maxio);

        var plans = await GetPlansAsync(api);

        Assert.AreEqual(250, plans.SubscriptionPlans.Count);
        Assert.IsFalse(plans.IsTruncated);
        Assert.AreEqual(2, _maxio.Count(FakeMaxio.LIST_PRODUCTS));
    }

    [TestMethod]
    public async Task ReportsTruncationWhenPagingDoesNotEnd()
    {
        var page = new JsonArray(Enumerable.Range(1, 200)
            .Select(i => (JsonNode)new JsonObject { ["product"] = FakeMaxio.Product(i, $"plan-{i}", $"Plan {i}", i) }).ToArray());
        _maxio.Faults[FakeMaxio.LIST_PRODUCTS] = _ => Task.FromResult(FakeMaxio.Json(HttpStatusCode.OK, page));
        using var api = new SubscriptionApi(_maxio);

        var plans = await GetPlansAsync(api);

        Assert.IsTrue(plans.IsTruncated);
        Assert.AreEqual(200, plans.SubscriptionPlans.Count);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await api.SubscribeAsync("beyond-the-cut")).StatusCode);
        Assert.AreEqual(0, _maxio.Count(FakeMaxio.CREATE_CUSTOMER));
    }

    [TestMethod]
    public async Task ReturnsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.Faults[FakeMaxio.READ_SITE] = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var api = new SubscriptionApi(_maxio);

        var plans = await GetPlansAsync(api);

        Assert.AreEqual(2, plans.SubscriptionPlans.Count);
        Assert.IsNull(plans.SubscriptionPlans[0].Currency);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.NotFound, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.UnprocessableEntity, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable)]
    public async Task HidesProviderFailureDetail(HttpStatusCode fromMaxio, HttpStatusCode expected)
    {
        _maxio.Faults[FakeMaxio.LIST_PRODUCTS] = _ => Task.FromResult(FakeMaxio.Json(fromMaxio, "secret detail"));
        using var api = new SubscriptionApi(_maxio);

        var response = await api.CreateClientFor(SubscriptionApi.SHOPPER).GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("secret detail") || body.Contains("chargify") || body.Contains("MaxioAdvancedBilling"), body);
    }

    [TestMethod]
    public async Task DerivesAddressFromSubdomain()
    {
        using var api = new SubscriptionApi(_maxio);

        await GetPlansAsync(api);

        Assert.IsTrue(_maxio.Requests.All(r => r.Uri.Host == "test-site.chargify.com"));
        Assert.IsTrue(_maxio.Requests.All(r => r.Authorization == "Basic dGVzdC1rZXk6eA=="));
    }

    [TestMethod]
    public async Task UsesBaseUrlInsteadOfSubdomainWhenSet()
    {
        using var api = new SubscriptionApi(_maxio, new() { ["Maxio:BaseUrl"] = "http://billing.example:8080", ["Maxio:Subdomain"] = "" });

        await GetPlansAsync(api);

        Assert.IsTrue(_maxio.Requests.All(r => r.Uri.GetLeftPart(System.UriPartial.Authority) == "http://billing.example:8080"));
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey", "")]
    [DataRow("Maxio:Subdomain", " ")]
    [DataRow("Maxio:ProductFamilyHandle", "")]
    [DataRow("Maxio:BaseUrl", "not-a-url")]
    public void RefusesToStartOnBadSettings(string key, string value)
    {
        using var api = new SubscriptionApi(_maxio, new Dictionary<string, string?> { [key] = value });

        var exception = Assert.ThrowsException<OptionsValidationException>(() => api.CreateClientFor(null));

        StringAssert.Contains(exception.Message, key);
    }

    private static async Task<ListSubscriptionPlansResponse> GetPlansAsync(SubscriptionApi api)
    {
        var response = await api.CreateClientFor(SubscriptionApi.SHOPPER).GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;
    }
}
