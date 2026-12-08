using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// End-to-end flow against the real Maxio sandbox (no stubbing). Credentials come from user-secrets
/// (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment); nothing is configured in this repository.
/// </summary>
[TestClass]
public class BillingSandboxFlowTest
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpClient c, HttpMethod m, string url, object? body = null)
    {
        var req = new HttpRequestMessage(m, url);
        if (body != null) req.Content = JsonContent.Create(body);
        var res = await c.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        Console.WriteLine($"{m} {url} -> {(int)res.StatusCode} {text}");
        JsonElement el = default;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { el = JsonDocument.Parse(text).RootElement.Clone(); } catch (JsonException) { }
        }
        return (res.StatusCode, el);
    }

    [TestMethod]
    public async Task AnonymousAndNonAdminCallersAreRefused()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/plans")).StatusCode);
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var (status, _) = await Send(shopper, HttpMethod.Post, "/api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Forbidden, status);
    }

    [TestMethod]
    public async Task ValidationFailuresAreFourXx()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var (s1, _) = await Send(admin, HttpMethod.Post, "/api/admin/plans", new { name = "Gold", monthlyPrice = 5, brand = "NoSuchBrand" });
        Assert.AreEqual(HttpStatusCode.BadRequest, s1);
        var (s2, _) = await Send(admin, HttpMethod.Put, "/api/admin/subscriptions/1/next-billing-date", new { date = "2020-13-45" });
        Assert.AreEqual(HttpStatusCode.BadRequest, s2);
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var (s3, _) = await Send(shopper, HttpMethod.Get, "/api/subscriptions/1/usage?date=nope");
        Assert.AreEqual(HttpStatusCode.BadRequest, s3);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var stranger = Client(ApiTokenHelper.GetAdminUserToken()); // another identity than the shopper

        var suffix = DateTime.UtcNow.ToString("yyMMddHHmmss");
        var (cs, created) = await Send(admin, HttpMethod.Post, "/api/admin/plans", new { name = $"Flow A {suffix}", monthlyPrice = 12.50m, brand = "Azure" });
        Assert.AreEqual(HttpStatusCode.Created, cs);
        var handleA = created.GetProperty("handle").GetString()!;
        var planIdA = created.GetProperty("planId").GetInt32();
        var (_, createdB) = await Send(admin, HttpMethod.Post, "/api/admin/plans", new { name = $"Flow B {suffix}", monthlyPrice = 20m, brand = "Azure" });
        var handleB = createdB.GetProperty("handle").GetString()!;

        var (ps, plans) = await Send(shopper, HttpMethod.Get, "/api/plans");
        Assert.AreEqual(HttpStatusCode.OK, ps);
        StringAssert.Contains(plans.ToString(), handleA);

        var (ss, sub) = await Send(shopper, HttpMethod.Post, "/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, ss);
        var id = sub.GetProperty("subscriptionId").GetInt32();

        var (gs, got) = await Send(shopper, HttpMethod.Get, $"/api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.OK, gs);
        Assert.IsTrue(got.TryGetProperty("paid", out _));

        var (ns, _) = await Send(stranger, HttpMethod.Get, $"/api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, ns);

        var (u, usage) = await Send(shopper, HttpMethod.Get, $"/api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, u);

        var (p, _) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{id}/pause");
        Console.WriteLine($"pause: {p}");
        var (r, _) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{id}/resume");
        Console.WriteLine($"resume: {r}");

        var (sw, swd) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{id}/switch", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.OK, sw);
        Assert.AreEqual(handleB, swd.GetProperty("planHandle").GetString());

        var (cn, _) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{id}/cancel");
        Assert.AreEqual(HttpStatusCode.OK, cn);
        var (cn2, _) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{id}/cancel");
        Assert.AreEqual(HttpStatusCode.Conflict, cn2);

        var (sc, scd) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{id}/switch", new { planHandle = handleA });
        Console.WriteLine($"switch canceled: {sc}");
        var (rs, _) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{id}/restart");
        Console.WriteLine($"restart: {rs}");

        var future = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var (nb, _) = await Send(admin, HttpMethod.Put, $"/api/admin/subscriptions/{id}/next-billing-date", new { date = future });
        Console.WriteLine($"next billing: {nb}");

        var (cp, _) = await Send(admin, HttpMethod.Post, $"/api/admin/plans/{planIdA}/currency-prices", new { currency = "EUR", price = 11 });
        Console.WriteLine($"currency: {cp}");
    }
}
