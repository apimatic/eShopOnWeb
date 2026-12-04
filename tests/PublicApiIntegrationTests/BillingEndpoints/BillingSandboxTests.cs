using System;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end tests against the real Maxio sandbox (no stubbing). Credentials come from the
/// Maxio:* configuration keys (user-secrets).
/// </summary>
[TestClass]
public class BillingSandboxTests
{
    private static WebApplicationFactory<Program> _factory = null!;
    private static HttpClient _http = null!;
    private static readonly string Suffix = Guid.NewGuid().ToString("N")[..8];
    private static string _planA = null!;
    private static string _planB = null!;
    private static int _planAId;

    [ClassInitialize]
    public static async Task Init(TestContext _)
    {
        _factory = new WebApplicationFactory<Program>();
        _http = _factory.CreateClient();
        var (sa, a) = await Send(HttpMethod.Post, "/api/admin/plans", Admin,
            new { name = $"Test A {Suffix}", monthlyPrice = 10.5, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, sa, a.ToString());
        _planA = a.GetProperty("handle").GetString()!;
        _planAId = a.GetProperty("id").GetInt32();
        Assert.AreEqual("Azure", a.GetProperty("brand").GetString());
        var (sb, b) = await Send(HttpMethod.Post, "/api/admin/plans", Admin,
            new { name = $"Test B {Suffix}", price = 20, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Created, sb, b.ToString());
        _planB = b.GetProperty("handle").GetString()!;
    }

    [ClassCleanup]
    public static void Cleanup() => _factory.Dispose();

    private static string User => ApiTokenHelper.GetNormalUserToken();
    private static string Admin => ApiTokenHelper.GetAdminUserToken();

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpMethod m, string url, string? token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url);
        if (token != null) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null) r.Content = JsonContent.Create(body);
        var res = await _http.SendAsync(r);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text));
    }

    private static async Task<JsonElement> Ok(HttpMethod m, string url, object? body = null)
    {
        var (s, b) = await Send(m, url, User, body);
        Assert.AreEqual(HttpStatusCode.OK, s, b.ToString());
        return b;
    }

    private static async Task<int> Subscribe(string plan)
    {
        var (s, b) = await Send(HttpMethod.Post, "/api/subscriptions", User, new { planHandle = plan });
        Assert.AreEqual(HttpStatusCode.Created, s, b.ToString());
        return b.GetProperty("id").GetInt32();
    }

    private static string OtherShopperToken()
    {
        var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var d = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "someone.else@example.com") }),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        };
        var h = new JwtSecurityTokenHandler();
        return h.WriteToken(h.CreateToken(d));
    }

    [TestMethod]
    public async Task Plans_ListsNewPlanWithBrand_AndRequiresSignIn()
    {
        var (s, b) = await Send(HttpMethod.Get, "/api/plans", User);
        Assert.AreEqual(HttpStatusCode.OK, s);
        var plan = b.GetProperty("plans").EnumerateArray().First(p => p.GetProperty("handle").GetString() == _planA);
        Assert.AreEqual("Azure", plan.GetProperty("brand").GetString());
        Assert.AreEqual(1050, plan.GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/plans", null)).Status);
    }

    [TestMethod]
    public async Task AdminEndpoints_AreForAdministratorsOnly_AndValidate()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/admin/plans", User, new { name = "x", price = 1, brandId = 1 })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/admin/plans", Admin, new { name = "x", price = 1, brandId = 999 })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/admin/plans", Admin, new { name = "x", price = -1, brandId = 1 })).Status);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/api/admin/plans", Admin, new { name = $"Test A {Suffix}", price = 1, brandId = 1 })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, "/api/admin/subscriptions/1/next-billing-date", User, new { date = "2030-01-01" })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/api/admin/plans/{_planAId}/currency-prices", User, new { currency = "EUR", price = 5 })).Status);
    }

    [TestMethod]
    public async Task CurrencyPrice_RefusesWithReason_WhenSiteLacksCurrency()
    {
        // The sandbox site defines no extra currency: Maxio's refusal reaches the caller as a 4xx with its reason.
        var (s, b) = await Send(HttpMethod.Post, $"/api/admin/plans/{_planAId}/currency-prices", Admin, new { currency = "EUR", price = 9 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, s, b.ToString());
        StringAssert.Contains(b.GetProperty("Message").GetString(), "site");
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/admin/plans/99/currency-prices", Admin, new { currency = "EUR", price = 9 })).Status);
    }

    [TestMethod]
    public async Task Lifecycle_Subscribe_Pause_Resume_Switch_Cancel_Restart_NextBillingDate()
    {
        var id = await Subscribe(_planA);
        var second = await Subscribe(_planB);        // several plans at once
        Assert.AreNotEqual(id, second);

        var (s, b) = await Send(HttpMethod.Get, $"/api/subscriptions/{id}", User);
        Assert.AreEqual(HttpStatusCode.OK, s);
        Assert.AreEqual(_planA, b.GetProperty("planHandle").GetString());
        Assert.IsFalse(b.GetProperty("paid").GetBoolean(), "an unpaid first invoice means the shopper still owes money");

        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/subscriptions/{id}", OtherShopperToken())).Status);

        Assert.AreEqual("on_hold", (await Ok(HttpMethod.Post, $"/api/subscriptions/{id}/pause")).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"/api/subscriptions/{id}/pause", User)).Status);
        Assert.AreEqual("active", (await Ok(HttpMethod.Post, $"/api/subscriptions/{id}/resume")).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"/api/subscriptions/{id}/resume", User)).Status);

        var sw = await Ok(HttpMethod.Post, $"/api/subscriptions/{id}/switch", new { planHandle = _planB });
        Assert.AreEqual(_planB, sw.GetProperty("planHandle").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"/api/subscriptions/{id}/switch", User, new { planHandle = _planB })).Status);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/subscriptions/{id}/switch", User, new { planHandle = "nope-nope" })).Status);

        Assert.AreEqual("canceled", (await Ok(HttpMethod.Post, $"/api/subscriptions/{id}/cancel")).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"/api/subscriptions/{id}/cancel", User)).Status);

        // switching a canceled subscription still puts it on the new plan
        var swc = await Ok(HttpMethod.Post, $"/api/subscriptions/{id}/switch", new { planHandle = _planA });
        Assert.AreEqual(_planA, swc.GetProperty("planHandle").GetString());

        Assert.AreEqual("active", (await Ok(HttpMethod.Post, $"/api/subscriptions/{id}/restart")).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"/api/subscriptions/{id}/restart", User)).Status);

        var date = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd");
        var nb = await Send(HttpMethod.Put, $"/api/admin/subscriptions/{id}/next-billing-date", Admin, new { date });
        Assert.AreEqual(HttpStatusCode.OK, nb.Status, nb.Body.ToString());
        StringAssert.StartsWith(nb.Body.GetProperty("nextBillingAt").GetString(), date);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, $"/api/admin/subscriptions/{id}/next-billing-date", Admin, new { date = "2001-01-01" })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, $"/api/admin/subscriptions/{id}/next-billing-date", Admin, new { date = "2030-02-31" })).Status);
    }

    [TestMethod]
    public async Task Usage_ReturnsOnlyTheChosenDay()
    {
        var client = _factory.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var id = await Subscribe(_planA);

        var fam = (await client.ProductFamilies.ListProductFamilies(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest()))
            .Select(f => f.ProductFamily).First(f => f!.Handle == "eshop-plans")!;
        var comp = await client.Components.CreateMeteredComponent(new MaxioAdvancedBilling.Requests.Components.CreateMeteredComponentRequest
        {
            ProductFamilyId = fam.Id!.Value.ToString(),
            Body = new CreateMeteredComponent
            {
                MeteredComponent = new MeteredComponent
                {
                    Name = $"Calls {Guid.NewGuid():N}"[..20],
                    UnitName = "call",
                    PricingScheme = PricingScheme.PerUnit,
                    UnitPrice = "0.10"
                }
            }
        });
        var compId = comp.Component.Id!.Value;
        await client.SubscriptionComponents.CreateUsage(new MaxioAdvancedBilling.Requests.SubscriptionComponents.CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = id,
            ComponentId = compId,
            Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 7, Memo = "today" } }
        });

        // The site's day: usage was recorded just now.
        var sub = await Send(HttpMethod.Get, $"/api/subscriptions/{id}", User);
        var today = DateTimeOffset.Parse(sub.Body.GetProperty("nextBillingAt").GetString()!).Offset;
        var day = DateTimeOffset.UtcNow.ToOffset(today).ToString("yyyy-MM-dd");
        var (s, b) = await Send(HttpMethod.Get, $"/api/subscriptions/{id}/usage?date={day}", User);
        Assert.AreEqual(HttpStatusCode.OK, s, b.ToString());
        Assert.AreEqual(1, b.GetProperty("usages").GetArrayLength(), b.ToString());
        Assert.AreEqual("7", b.GetProperty("usages")[0].GetProperty("quantity").GetString());

        var other = await Send(HttpMethod.Get, $"/api/subscriptions/{id}/usage?date=2020-01-01", User);
        Assert.AreEqual(0, other.Body.GetProperty("usages").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(HttpMethod.Get, $"/api/subscriptions/{id}/usage?date=31-12-2020", User)).Status);
    }
}
