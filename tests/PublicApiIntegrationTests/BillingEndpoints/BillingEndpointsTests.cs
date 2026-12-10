using System.Collections.Generic;
using System.Linq;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These run against the Maxio sandbox (the settings come from the Maxio: configuration section,
/// i.e. user-secrets) — Maxio is never stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static HttpClient Client(string token, WebApplicationFactory<Program>? factory = null)
    {
        var client = (factory ?? new WebApplicationFactory<Program>()).CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper(WebApplicationFactory<Program>? factory = null) => Client(ApiTokenHelper.GetNormalUserToken(), factory);
    private static HttpClient Admin(WebApplicationFactory<Program>? factory = null) => Client(ApiTokenHelper.GetAdminUserToken(), factory);

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement;
    }

    private static async Task<string> CreatePlanAsync(HttpClient admin, string brand, decimal price)
    {
        var name = "Test " + Guid.NewGuid().ToString("N")[..8];
        var created = await ReadAsync(await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brand }, Json), HttpStatusCode.Created);
        return created.GetProperty("plan").GetProperty("handle").GetString()!;
    }

    // ---- settings ------------------------------------------------------------------------------

    [TestMethod]
    public void SettingsRefuseToLoadWhenAKeyIsMissingOrBlank()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new[]
        {
            new KeyValuePair<string, string?>("Maxio:ApiKey", "  "),
            new KeyValuePair<string, string?>("Maxio:Environment", "MARS"),
        }).Build();

        var ex = Assert.ThrowsException<InvalidOperationException>(() => MaxioSettings.Load(config));
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
        StringAssert.Contains(ex.Message, "Maxio:Subdomain");
        StringAssert.Contains(ex.Message, "Maxio:Environment");
    }

    [TestMethod]
    public void SettingsTakeBaseUrlAsAnOptionalOverride()
    {
        var values = new[]
        {
            new KeyValuePair<string, string?>("Maxio:ApiKey", "k"),
            new KeyValuePair<string, string?>("Maxio:Subdomain", "s"),
            new KeyValuePair<string, string?>("Maxio:Environment", "us"),
        };
        Assert.IsNull(MaxioSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(values).Build()).BaseUrl);

        var withUrl = new ConfigurationBuilder().AddInMemoryCollection(values)
            .AddInMemoryCollection(new[] { new KeyValuePair<string, string?>("Maxio:BaseUrl", "https://example.test/x") }).Build();
        Assert.AreEqual("https://example.test/x", MaxioSettings.Load(withUrl).BaseUrl);
    }

    // ---- authorization -------------------------------------------------------------------------

    [TestMethod]
    public async Task EndpointsNeedASignedInUserAndStaffEndpointsNeedTheAdministratorRole()
    {
        var anonymous = new WebApplicationFactory<Program>().CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscriptions/1")).StatusCode);

        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" }, Json)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" }, Json)).StatusCode);
    }

    // ---- staff: plans --------------------------------------------------------------------------

    [TestMethod]
    public async Task StaffCanAddAPlanOnlyForACatalogBrandAndItIsThenListedForShoppers()
    {
        var admin = Admin();
        var bad = await admin.PostAsJsonAsync("api/admin/plans", new { name = "Nope", monthlyPrice = 5, brand = "No Such Brand" }, Json);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, bad.StatusCode);

        var handle = await CreatePlanAsync(admin, "Azure", 12.5m);
        var plans = await ReadAsync(await Shopper().GetAsync("api/plans"), HttpStatusCode.OK);
        var listed = plans.GetProperty("plans").EnumerateArray().Where(p => p.GetProperty("handle").GetString() == handle).ToList();
        Assert.AreEqual(1, listed.Count);
        Assert.AreEqual(12.5m, listed[0].GetProperty("monthlyPrice").GetDecimal());
        Assert.AreEqual("Azure", listed[0].GetProperty("brand").GetString());
    }

    [TestMethod]
    public async Task PricingAPlanInACurrencyTheSiteDoesNotBillInIsRefusedWithAReason()
    {
        var admin = Admin();
        var handle = await CreatePlanAsync(admin, "Azure", 3m);
        var plans = await ReadAsync(await Shopper().GetAsync("api/plans"), HttpStatusCode.OK);
        var planId = plans.GetProperty("plans").EnumerateArray().First(p => p.GetProperty("handle").GetString() == handle).GetProperty("planId").GetInt32();

        var response = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "XXX", price = 10 }, Json);
        var body = await ReadAsync(response, HttpStatusCode.UnprocessableEntity);
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("Message").GetString()));
    }

    // ---- shopper: the whole lifecycle ----------------------------------------------------------

    [TestMethod]
    public async Task ShopperCanSubscribePauseResumeCancelRestartAndSwitch()
    {
        var admin = Admin();
        var shopper = Shopper();
        var planA = await CreatePlanAsync(admin, "Azure", 10m);
        var planB = await CreatePlanAsync(admin, ".NET", 20m);

        var sub = (await ReadAsync(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA }, Json), HttpStatusCode.Created)).GetProperty("subscription");
        var id = sub.GetProperty("subscriptionId").GetInt32();
        Assert.AreEqual(planA, sub.GetProperty("planHandle").GetString());
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "a priced plan billed by invoice is owed until paid");

        // the same plan twice is refused; a different plan is fine
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA }, Json)).StatusCode);
        var second = (await ReadAsync(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planB }, Json), HttpStatusCode.Created)).GetProperty("subscription");
        Assert.AreNotEqual(id, second.GetProperty("subscriptionId").GetInt32());

        // someone else's view of it: not found
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.GetAsync($"api/subscriptions/{id}")).StatusCode);

        var url = $"api/subscriptions/{id}";
        var state = async (HttpResponseMessage r, HttpStatusCode code) => (await ReadAsync(r, code)).GetProperty("subscription").GetProperty("state").GetString();

        Assert.AreEqual("on_hold", await state(await shopper.PostAsync(url + "/pause", null), HttpStatusCode.OK));
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync(url + "/pause", null)).StatusCode);
        Assert.AreEqual("active", await state(await shopper.PostAsync(url + "/resume", null), HttpStatusCode.OK));
        Assert.AreEqual("canceled", await state(await shopper.PostAsync(url + "/cancel", null), HttpStatusCode.OK));
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync(url + "/cancel", null)).StatusCode);

        // switching a canceled subscription puts the shopper on the new plan
        var planC = await CreatePlanAsync(admin, "Azure", 7m);
        var switched = (await ReadAsync(await shopper.PostAsJsonAsync(url + "/switch", new { planHandle = planC }, Json), HttpStatusCode.OK)).GetProperty("subscription");
        Assert.AreEqual(planC, switched.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", switched.GetProperty("state").GetString());

        // an active one can be restarted only after it is canceled
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync(url + "/restart", null)).StatusCode);
        Assert.AreEqual("canceled", await state(await shopper.PostAsync(url + "/cancel", null), HttpStatusCode.OK));
        Assert.AreEqual("active", await state(await shopper.PostAsync(url + "/restart", null), HttpStatusCode.OK));

        var onB = (await ReadAsync(await shopper.PostAsJsonAsync(url + "/switch", new { planHandle = planA }, Json), HttpStatusCode.OK)).GetProperty("subscription");
        Assert.AreEqual(planA, onB.GetProperty("planHandle").GetString());

        // a plan the shop does not offer
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync(url + "/switch", new { planHandle = "no-such-plan" }, Json)).StatusCode);

        // usage: bad date refused, a quiet day is empty
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync(url + "/usage?date=tomorrow")).StatusCode);
        var usage = await ReadAsync(await shopper.GetAsync(url + "/usage?date=2020-01-01"), HttpStatusCode.OK);
        Assert.AreEqual("2020-01-01", usage.GetProperty("usage").GetProperty("date").GetString());

        // staff set the next billing date
        var nextBilling = await ReadAsync(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2030-03-15" }, Json), HttpStatusCode.OK);
        StringAssert.StartsWith(nextBilling.GetProperty("nextBilling").GetProperty("nextBillingAt").GetString(), "2030-03-15");
        var after = await ReadAsync(await shopper.GetAsync(url), HttpStatusCode.OK);
        StringAssert.StartsWith(after.GetProperty("subscription").GetProperty("nextBillingAt").GetString(), "2030-03-15");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" }, Json)).StatusCode);
    }

    // ---- unknown outcome -----------------------------------------------------------------------

    /// <summary>Lets the real request through to Maxio, then fails the connection as if the answer was lost.</summary>
    private sealed class LoseTheAnswerHandler : DelegatingHandler
    {
        public int CreateAttempts;

        public LoseTheAnswerHandler() : base(new HttpClientHandler()) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref CreateAttempts);
                response.Dispose();
                throw new HttpRequestException("connection reset after the write was sent");
            }
            return response;
        }
    }

    [TestMethod]
    public async Task ASubscribeWhoseAnswerIsLostIsSettledByLookingTheSubscriptionUp()
    {
        var handler = new LoseTheAnswerHandler();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton(sp =>
            {
                var settings = sp.GetRequiredService<MaxioSettings>();
                var options = new MaxioAdvancedBillingClientOptions
                {
                    BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                    Environment = settings.Environment.Equals("EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us,
                };
                options.Server.Production.Us.Site = settings.Subdomain;
                options.Server.Production.Eu.Site = settings.Subdomain;
                if (settings.BaseUrl is not null) { options.Server.Production.Us.BaseUrl = settings.BaseUrl; options.Server.Production.Eu.BaseUrl = settings.BaseUrl; }
                return new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
            })));

        var plan = await CreatePlanAsync(Admin(factory), "Azure", 4m);
        var shopper = Shopper(factory);

        var sub = (await ReadAsync(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan }, Json), HttpStatusCode.Created)).GetProperty("subscription");
        Assert.AreEqual(1, handler.CreateAttempts, "the write must be sent exactly once");
        Assert.AreEqual(plan, sub.GetProperty("planHandle").GetString());

        // and the subscription it found is the shopper's own
        var id = sub.GetProperty("subscriptionId").GetInt32();
        await ReadAsync(await shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = plan }, Json)).StatusCode);
    }
}
