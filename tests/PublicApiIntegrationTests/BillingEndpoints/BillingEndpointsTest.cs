using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Components;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end tests of the billing endpoints against the real Maxio sandbox (no stubs).
/// The credentials come from the Maxio:* configuration (user-secrets or environment).
/// Each test creates its own uniquely named plan, so runs do not collide.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static WebApplicationFactory<Program> _factory = null!;
    private static HttpClient _admin = null!;
    private static HttpClient _shopper = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        _factory = new WebApplicationFactory<Program>();
        _admin = Client(ApiTokenHelper.GetAdminUserToken());
        _shopper = Client(ApiTokenHelper.GetNormalUserToken());
    }

    [ClassCleanup]
    public static void Cleanup() => _factory.Dispose();

    private static HttpClient Client(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpClient client, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<(int Id, string Handle)> NewPlan(string label, decimal price = 6m, int brandId = 1)
    {
        var name = $"IT {label} {Guid.NewGuid():N}"[..24];
        var (status, plan) = await Send(_admin, HttpMethod.Post, "api/admin/plans", new { name, monthlyPrice = price, brandId });
        Assert.AreEqual(HttpStatusCode.Created, status, plan.ToString());
        return (plan.GetProperty("id").GetInt32(), plan.GetProperty("handle").GetString()!);
    }

    private static async Task<int> Subscribe(string handle)
    {
        var (status, sub) = await Send(_shopper, HttpMethod.Post, "api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(HttpStatusCode.Created, status, sub.ToString());
        return sub.GetProperty("id").GetInt32();
    }

    private static string State(JsonElement sub) => sub.GetProperty("state").GetString()!;

    [TestMethod]
    public async Task Plans_AreListedForShoppers_AndTheNewPlanIsOffered()
    {
        var (_, handle) = await NewPlan("List");
        var (status, list) = await Send(_shopper, HttpMethod.Get, "api/plans");
        Assert.AreEqual(HttpStatusCode.OK, status);
        var handles = new List<string>();
        foreach (var p in list.GetProperty("plans").EnumerateArray()) handles.Add(p.GetProperty("handle").GetString()!);
        CollectionAssert.Contains(handles, handle);
    }

    [TestMethod]
    public async Task Staff_Endpoints_RefuseShoppers_AndValidateInput()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(_shopper, HttpMethod.Post, "api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(_admin, HttpMethod.Post, "api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 9999 })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(_admin, HttpMethod.Post, "api/admin/plans", new { name = "x", monthlyPrice = -1, brandId = 1 })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(_shopper, HttpMethod.Put, "api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(_shopper, HttpMethod.Post, "api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).Status);
    }

    [TestMethod]
    public async Task Subscribe_RefusesUnknownPlans_AndAllowsSeveralSubscriptions()
    {
        var (_, handle) = await NewPlan("Multi");
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(_shopper, HttpMethod.Post, "api/subscriptions", new { planHandle = "no-such-plan" })).Status);

        var first = await Subscribe(handle);
        var second = await Subscribe(handle);
        Assert.AreNotEqual(first, second);

        var (status, sub) = await Send(_shopper, HttpMethod.Get, $"api/subscriptions/{first}");
        Assert.AreEqual(HttpStatusCode.OK, status);
        Assert.IsFalse(sub.GetProperty("paid").GetBoolean(), "the signup charge is still owed, so paid must be false");
    }

    [TestMethod]
    public async Task Subscription_BelongsToItsOwner_Only()
    {
        var (_, handle) = await NewPlan("Owner");
        var id = await Subscribe(handle);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(_admin, HttpMethod.Get, $"api/subscriptions/{id}")).Status);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(_admin, HttpMethod.Post, $"api/subscriptions/{id}/cancel")).Status);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(_shopper, HttpMethod.Get, "api/subscriptions/1")).Status);
    }

    [TestMethod]
    public async Task PauseResume_CancelRestart_AndSwitchOfACancelledSubscription()
    {
        var (_, handleA) = await NewPlan("A");
        var (_, handleB) = await NewPlan("B", 9m, 2);
        var id = await Subscribe(handleA);
        var url = $"api/subscriptions/{id}";

        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(_shopper, HttpMethod.Post, $"{url}/resume")).Status);
        var (s, paused) = await Send(_shopper, HttpMethod.Post, $"{url}/pause");
        Assert.AreEqual(HttpStatusCode.OK, s, paused.ToString());
        Assert.AreEqual("on_hold", State(paused));
        var (_, resumed) = await Send(_shopper, HttpMethod.Post, $"{url}/resume");
        Assert.AreEqual("active", State(resumed));

        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(_shopper, HttpMethod.Post, $"{url}/restart")).Status);
        var (_, cancelled) = await Send(_shopper, HttpMethod.Post, $"{url}/cancel");
        Assert.AreEqual("canceled", State(cancelled));

        var (sw, switched) = await Send(_shopper, HttpMethod.Post, $"{url}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, sw, switched.ToString());
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

        var (_, restarted) = await Send(_shopper, HttpMethod.Post, $"{url}/restart");
        Assert.AreEqual("active", State(restarted));
        Assert.AreEqual(handleB, restarted.GetProperty("planHandle").GetString());
    }

    [TestMethod]
    public async Task Usage_IsReportedForTheDayAsked_Only()
    {
        var (planId, handle) = await NewPlan("Use");
        var client = _factory.Services.GetRequiredService<MaxioAdvancedBillingClient>();

        // Another system records metered usage in Maxio: do the same here, straight through the SDK.
        var product = await client.Products.ReadProduct(new ReadProductRequest { ProductId = planId });
        var familyId = product.Product.ProductFamily!.Id!.Value;
        var component = await client.Components.CreateMeteredComponent(new CreateMeteredComponentRequest
        {
            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
            Body = new CreateMeteredComponent
            {
                MeteredComponent = new MeteredComponent
                {
                    Name = $"Calls {Guid.NewGuid():N}"[..12],
                    UnitName = "call",
                    PricingScheme = PricingScheme.PerUnit,
                    UnitPrice = UnitPrice1.String("0.10"),
                },
            },
        });
        var componentId = component.Component.Id!.Value;

        var id = await Subscribe(handle);
        foreach (var quantity in new[] { 3d, 4d })
        {
            await client.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
            {
                SubscriptionIdOrReference = id,
                ComponentId = componentId,
                Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = quantity, Memo = "integration test" } },
            });
        }

        // "Today" is the site's calendar day, which is the offset Maxio reports its timestamps in.
        var (_, sub) = await Send(_shopper, HttpMethod.Get, $"api/subscriptions/{id}");
        var offset = DateTimeOffset.Parse(sub.GetProperty("currentPeriodEndsAt").GetString()!, CultureInfo.InvariantCulture).Offset;
        var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;

        var (status, todayUsage) = await Send(_shopper, HttpMethod.Get, $"api/subscriptions/{id}/usage?date={today:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, status, todayUsage.ToString());
        Assert.AreEqual(7m, todayUsage.GetProperty("totalQuantity").GetDecimal());

        var (_, otherDay) = await Send(_shopper, HttpMethod.Get, $"api/subscriptions/{id}/usage?date={today.AddDays(-1):yyyy-MM-dd}");
        Assert.AreEqual(0m, otherDay.GetProperty("totalQuantity").GetDecimal());
        var (_, nextDay) = await Send(_shopper, HttpMethod.Get, $"api/subscriptions/{id}/usage?date={today.AddDays(1):yyyy-MM-dd}");
        Assert.AreEqual(0m, nextDay.GetProperty("totalQuantity").GetDecimal());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(_shopper, HttpMethod.Get, $"api/subscriptions/{id}/usage?date=yesterday")).Status);
    }

    [TestMethod]
    public async Task NextBillingDate_IsSet_AlsoForACancelledSubscription()
    {
        var (_, handle) = await NewPlan("Bill");
        var id = await Subscribe(handle);
        var target = DateTime.UtcNow.Date.AddDays(20);
        var url = $"api/admin/subscriptions/{id}/next-billing-date";

        var (status, sub) = await Send(_admin, HttpMethod.Put, url, new { date = target.ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, status, sub.ToString());
        Assert.AreEqual(target.ToString("yyyy-MM-dd"), DateTimeOffset.Parse(sub.GetProperty("currentPeriodEndsAt").GetString()!, CultureInfo.InvariantCulture).ToString("yyyy-MM-dd"));

        await Send(_shopper, HttpMethod.Post, $"api/subscriptions/{id}/cancel");
        var later = target.AddDays(3);
        var (status2, sub2) = await Send(_admin, HttpMethod.Put, url, new { date = later.ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, status2, sub2.ToString());
        Assert.AreEqual("active", State(sub2), "a cancelled subscription must be brought back so it is billed on the date");

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(_admin, HttpMethod.Put, url, new { date = "2000-01-01" })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(_admin, HttpMethod.Put, url, new { date = "2030-02-30" })).Status);
    }

    [TestMethod]
    public async Task CurrencyPrice_IsRefusedWithAReason_WhenTheSiteHasNoSuchCurrency()
    {
        var (planId, _) = await NewPlan("Cur");
        var (status, body) = await Send(_admin, HttpMethod.Post, $"api/admin/plans/{planId}/currency-prices", new { currency = "ZZZ", price = 5 });
        Assert.AreEqual(HttpStatusCode.BadRequest, status);
        StringAssert.Contains(body.GetProperty("Message").GetString(), "ZZZ");
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(_admin, HttpMethod.Post, "api/admin/plans/1/currency-prices", new { currency = "EUR", price = 5 })).Status);
    }
}
