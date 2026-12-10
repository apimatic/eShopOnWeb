using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs the billing endpoints end to end against the Maxio sandbox (credentials come from user-secrets, Maxio:* keys).
/// Nothing is stubbed. Every plan and subscription uses unique names and subscriptions are cancelled at the end.
/// </summary>
[TestClass]
public class BillingSandboxTest
{
    public TestContext TestContext { get; set; } = null!;

    private static HttpClient As(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private async Task<JsonElement> Json(HttpResponseMessage r, HttpStatusCode expected)
    {
        var body = await r.Content.ReadAsStringAsync();
        TestContext.WriteLine($"{(int)r.StatusCode} {r.RequestMessage?.Method} {r.RequestMessage?.RequestUri?.AbsolutePath}: {body}");
        Assert.AreEqual(expected, r.StatusCode, body);
        return string.IsNullOrWhiteSpace(body) ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/plans")).StatusCode);
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task ValidationErrorsAreFourXx()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = "", monthlyPrice = 1, brandId = 1 }), HttpStatusCode.BadRequest);
        await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Ok", monthlyPrice = 1, brandId = 9999 }), HttpStatusCode.BadRequest);
        await Json(await admin.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "nope" }), HttpStatusCode.BadRequest);
        var shopper = As(ApiTokenHelper.GetUserToken($"v{Guid.NewGuid():N}@example.com"));
        await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "does-not-exist" }), HttpStatusCode.NotFound);
        await Json(await shopper.GetAsync("api/subscriptions/1/usage?date=2024-13-40"), HttpStatusCode.BadRequest);
    }

    /// <summary>Metered usage is recorded by "another system": here the SDK itself plays that system.</summary>
    [TestMethod]
    public async Task UsageForADayReturnsOnlyThatDaysRecords()
    {
        var run = Guid.NewGuid().ToString("N")[..8];
        var maxio = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<MaxioAdvancedBilling.MaxioAdvancedBillingClient>(ProgramTest.Services);
        var admin = As(ApiTokenHelper.GetAdminUserToken());

        var plan = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Usage {run}", monthlyPrice = 5m, brandId = 3 }), HttpStatusCode.Created);
        var handle = plan.GetProperty("handle").GetString()!;
        // the family exists now; add the metered component before subscribing
        var comp = await maxio.Components.CreateMeteredComponent(new MaxioAdvancedBilling.Requests.Components.CreateMeteredComponentRequest
        {
            ProductFamilyId = (await maxio.ProductFamilies.ListProductFamilies(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest()))
                .First(f => f.ProductFamily?.Handle == "eshop-brand-3").ProductFamily!.Id!.Value.ToString(),
            Body = new MaxioAdvancedBilling.Models.CreateMeteredComponent
            {
                MeteredComponent = new MaxioAdvancedBilling.Models.MeteredComponent
                {
                    Name = $"API calls {run}",
                    UnitName = "call",
                    PricingScheme = MaxioAdvancedBilling.Models.Enums.PricingScheme.PerUnit,
                    UnitPrice = MaxioAdvancedBilling.Models.AnyOf.UnitPrice1.String("0.01"),
                },
            },
        });
        var componentId = comp.Component.Id!.Value;

        var shopper = As(ApiTokenHelper.GetUserToken($"usage.{run}@example.com"));
        var sub = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }), HttpStatusCode.Created);
        var id = sub.GetProperty("subscriptionId").GetInt32();
        try
        {
            await maxio.SubscriptionComponents.CreateUsage(new MaxioAdvancedBilling.Requests.SubscriptionComponents.CreateUsageOperationRequest
            {
                SubscriptionIdOrReference = id,
                ComponentId = componentId,
                Body = new MaxioAdvancedBilling.Models.CreateUsageRequest
                {
                    Usage = new MaxioAdvancedBilling.Models.CreateUsage { Quantity = 7, Memo = "today" },
                },
            });
            // the site's time zone may be ahead of UTC, so "today" at the site can be tomorrow in UTC
            decimal total = 0;
            foreach (var d in new[] { DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, DateTime.UtcNow.AddDays(1) })
            {
                var day = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={d:yyyy-MM-dd}"), HttpStatusCode.OK);
                total += day.GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("totalQuantity").GetDecimal());
            }
            Assert.AreEqual(7m, total, "the record must be reported on exactly one day");
            var yesterday = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow.AddDays(-3):yyyy-MM-dd}"), HttpStatusCode.OK);
            Assert.AreEqual(0m, yesterday.GetProperty("components").EnumerateArray().Sum(c => c.GetProperty("totalQuantity").GetDecimal()));
        }
        finally
        {
            await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        }
    }

    [TestMethod]
    public async Task FullLifecycleAgainstSandbox()
    {
        var run = Guid.NewGuid().ToString("N")[..8];
        var admin = As(ApiTokenHelper.GetAdminUserToken());

        var planA = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {run}", monthlyPrice = 12.50m, brandId = 1 }), HttpStatusCode.Created);
        var planB = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {run}", monthlyPrice = 20m, brandId = 1 }), HttpStatusCode.Created);
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        var planAId = planA.GetProperty("planId").GetInt32();

        // duplicate plan name in the same brand
        await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {run}", monthlyPrice = 1m, brandId = 1 }), HttpStatusCode.Conflict);

        var email = $"shopper.{run}@example.com";
        var shopper = As(ApiTokenHelper.GetUserToken(email));
        var other = As(ApiTokenHelper.GetUserToken($"other.{run}@example.com"));

        var plans = await Json(await shopper.GetAsync("api/plans"), HttpStatusCode.OK);
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        var sub = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Created);
        var id = sub.GetProperty("subscriptionId").GetInt32();
        try
        {
            // the same plan twice is refused
            await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Conflict);

            // ownership
            await Json(await other.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.NotFound);

            var got = await Json(await shopper.GetAsync($"api/subscriptions/{id}"), HttpStatusCode.OK);
            Assert.IsTrue(got.TryGetProperty("paid", out _));

            await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.Conflict);
            var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null), HttpStatusCode.OK);
            Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
            var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null), HttpStatusCode.OK);
            Assert.AreNotEqual("on_hold", resumed.GetProperty("state").GetString());

            var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }), HttpStatusCode.OK);
            Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

            var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}"), HttpStatusCode.OK);
            Assert.AreEqual(JsonValueKind.Array, usage.GetProperty("components").ValueKind);

            var next = DateTime.UtcNow.Date.AddDays(10);
            var moved = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next.ToString("yyyy-MM-dd") }), HttpStatusCode.OK);
            TestContext.WriteLine("moved: " + moved);

            var canceled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
            Assert.AreEqual("canceled", canceled.GetProperty("state").GetString());
            await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.Conflict);

            var back = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA }), HttpStatusCode.OK);
            Assert.AreEqual(handleA, back.GetProperty("planHandle").GetString());
            Assert.AreNotEqual("canceled", back.GetProperty("state").GetString());

            await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null), HttpStatusCode.OK);
            var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null), HttpStatusCode.OK);
            Assert.AreNotEqual("canceled", restarted.GetProperty("state").GetString());
        }
        finally
        {
            await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        }

        // currency price (staff)
        var cp = await admin.PostAsJsonAsync($"api/admin/plans/{planAId}/currency-prices", new { currency = "EUR", price = 11 });
        var cpBody = await cp.Content.ReadAsStringAsync();
        TestContext.WriteLine($"currency price {(int)cp.StatusCode}: {cpBody}");
        Assert.IsTrue((int)cp.StatusCode is 201 or 422 or 409, cpBody);
    }
}
