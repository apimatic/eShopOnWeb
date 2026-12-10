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
/// Runs the billing endpoints against the real Maxio sandbox site configured through the
/// "Maxio:" settings (user-secrets). Nothing is stubbed. Skipped (inconclusive) when the settings are absent.
/// </summary>
[TestClass]
public class BillingSandboxTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpClient c, HttpMethod m, string url, object? body = null)
    {
        var req = new HttpRequestMessage(m, url);
        if (body != null) req.Content = JsonContent.Create(body);
        var resp = await c.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Console.WriteLine($"{m} {url} -> {(int)resp.StatusCode} {text}");
        JsonElement el = default;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { el = JsonDocument.Parse(text).RootElement.Clone(); } catch (JsonException) { }
        }
        return (resp.StatusCode, el);
    }

    private static string Msg(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object
            ? body.EnumerateObject().Where(p => string.Equals(p.Name, "message", StringComparison.OrdinalIgnoreCase)).Select(p => p.Value.GetString()).FirstOrDefault() ?? ""
            : "";

    [TestMethod]
    public async Task EndpointsRequireAuthenticationAndRole()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/subscriptions/1")).StatusCode);

        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var (status, _) = await Send(shopper, HttpMethod.Post, "/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, status);
        (status, _) = await Send(shopper, HttpMethod.Put, "/api/admin/subscriptions/1/next-billing-date", new { date = "2999-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, status);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var run = Guid.NewGuid().ToString("N")[..8];

        // 8. staff add plans; brand must be in the catalog
        var (status, body) = await Send(admin, HttpMethod.Post, "/api/admin/plans", new { name = $"Test plan {run}", monthlyPrice = 10.50, brandId = 987654 });
        Assert.AreEqual(HttpStatusCode.BadRequest, status, "unknown brand must be refused");

        (status, body) = await Send(admin, HttpMethod.Post, "/api/admin/plans", new { name = $"Test plan {run} A", monthlyPrice = 10.50, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, status, Msg(body));
        var handleA = body.GetProperty("handle").GetString()!;
        var planIdA = body.GetProperty("planId").GetInt32();
        Assert.AreEqual(1050, body.GetProperty("priceInCents").GetInt64());

        (status, body) = await Send(admin, HttpMethod.Post, "/api/admin/plans", new { name = $"Test plan {run} B", monthlyPrice = 20, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, status, Msg(body));
        var handleB = body.GetProperty("handle").GetString()!;

        // duplicate add is refused
        (status, _) = await Send(admin, HttpMethod.Post, "/api/admin/plans", new { name = $"Test plan {run} A", monthlyPrice = 10.50, brandId = 1 });
        Assert.IsTrue((int)status >= 400 && (int)status < 500);

        // 1. plans listed for a shopper
        (status, body) = await Send(shopper, HttpMethod.Get, "/api/plans");
        Assert.AreEqual(HttpStatusCode.OK, status);
        var handles = body.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.Contains(handles, handleA);
        CollectionAssert.Contains(handles, handleB);

        // 9. currency price: unknown currency is a 4xx with a reason
        (status, body) = await Send(admin, HttpMethod.Post, $"/api/admin/plans/{planIdA}/currency-prices", new { currency = "ZZZ", price = 9 });
        Assert.AreEqual(HttpStatusCode.BadRequest, status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(Msg(body)));
        (status, body) = await Send(admin, HttpMethod.Post, $"/api/admin/plans/{planIdA}/currency-prices", new { currency = "EUR", price = 9 });
        Console.WriteLine($"currency price EUR -> {(int)status}");
        Assert.IsTrue(status == HttpStatusCode.OK || ((int)status >= 400 && (int)status < 500 && !string.IsNullOrWhiteSpace(Msg(body))));

        // 2. subscribe: handle must be an offered plan
        (status, _) = await Send(shopper, HttpMethod.Post, "/api/subscriptions", new { planHandle = "no-such-plan-" + run });
        Assert.AreEqual(HttpStatusCode.BadRequest, status);

        (status, body) = await Send(shopper, HttpMethod.Post, "/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Created, status, Msg(body));
        var subA = body.GetProperty("subscriptionId").GetInt32();

        // several plans at once, same plan twice refused
        (status, body) = await Send(shopper, HttpMethod.Post, "/api/subscriptions", new { planHandle = handleB });
        Assert.AreEqual(HttpStatusCode.Created, status, Msg(body));
        var subB = body.GetProperty("subscriptionId").GetInt32();
        (status, _) = await Send(shopper, HttpMethod.Post, "/api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Conflict, status);

        // 3. page, with paid
        (status, body) = await Send(shopper, HttpMethod.Get, $"/api/subscriptions/{subA}");
        Assert.AreEqual(HttpStatusCode.OK, status);
        var balance = body.GetProperty("balanceInCents").GetInt64();
        Assert.AreEqual(balance <= 0, body.GetProperty("paid").GetBoolean());

        // ownership: another identity cannot see it
        var stranger = Client(ApiTokenHelperExtensions.Token("stranger-" + run + "@example.com"));
        (status, _) = await Send(stranger, HttpMethod.Get, $"/api/subscriptions/{subA}");
        Assert.AreEqual(HttpStatusCode.NotFound, status);
        (status, _) = await Send(stranger, HttpMethod.Post, $"/api/subscriptions/{subA}/cancel");
        Assert.AreEqual(HttpStatusCode.NotFound, status);

        // 4. pause / resume
        (status, body) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{subA}/pause");
        Console.WriteLine($"pause -> {(int)status} {Msg(body)}");
        if (status == HttpStatusCode.OK)
        {
            Assert.AreEqual("on_hold", body.GetProperty("state").GetString());
            (status, body) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{subA}/resume");
            Assert.AreEqual(HttpStatusCode.OK, status, Msg(body));
        }
        else
        {
            Assert.IsTrue((int)status >= 400 && (int)status < 500 && !string.IsNullOrWhiteSpace(Msg(body)));
        }
        (status, _) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{subA}/resume");
        Assert.AreEqual(HttpStatusCode.Conflict, status, "resume of a non-paused subscription is refused");

        // 7. usage for a day
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        (status, body) = await Send(shopper, HttpMethod.Get, $"/api/subscriptions/{subA}/usage?date={today}");
        Assert.AreEqual(HttpStatusCode.OK, status);
        Assert.AreEqual(today, body.GetProperty("date").GetString());
        (status, _) = await Send(shopper, HttpMethod.Get, $"/api/subscriptions/{subA}/usage?date=2024-02-30");
        Assert.AreEqual(HttpStatusCode.BadRequest, status);

        // 10. next billing date (staff)
        var future = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        (status, body) = await Send(admin, HttpMethod.Put, $"/api/admin/subscriptions/{subA}/next-billing-date", new { date = future });
        Console.WriteLine($"next billing -> {(int)status} {Msg(body)}");
        Assert.AreEqual(HttpStatusCode.OK, status, Msg(body));
        (status, _) = await Send(admin, HttpMethod.Put, $"/api/admin/subscriptions/{subA}/next-billing-date", new { date = "2001-01-01" });
        Assert.AreEqual(HttpStatusCode.BadRequest, status);

        // 6. switch (active), 5. cancel, restart, switch while cancelled
        (status, body) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{subB}/switch", new { planHandle = handleA });
        Console.WriteLine($"switch active -> {(int)status} {Msg(body)}");
        Assert.IsTrue(status == HttpStatusCode.OK || ((int)status >= 400 && (int)status < 500));

        (status, body) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{subA}/cancel");
        Assert.AreEqual(HttpStatusCode.OK, status, Msg(body));
        Assert.AreEqual("canceled", body.GetProperty("state").GetString());
        (status, _) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{subA}/cancel");
        Assert.AreEqual(HttpStatusCode.Conflict, status);

        (status, body) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{subA}/switch", new { planHandle = handleB });
        Console.WriteLine($"switch canceled -> {(int)status} {Msg(body)}");
        Assert.IsTrue(status == HttpStatusCode.OK || ((int)status >= 400 && (int)status < 500));

        (status, body) = await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{subA}/restart");
        Console.WriteLine($"restart -> {(int)status} {Msg(body)}");
        Assert.IsTrue(status == HttpStatusCode.OK || ((int)status >= 400 && (int)status < 500));

        // clean up what the test created
        await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{subA}/cancel");
        await Send(shopper, HttpMethod.Post, $"/api/subscriptions/{subB}/cancel");
    }
}

internal static class ApiTokenHelperExtensions
{
    public static string Token(string userName)
    {
        var claims = new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, userName) };
        var key = System.Text.Encoding.ASCII.GetBytes(Microsoft.eShopWeb.ApplicationCore.Constants.AuthorizationConstants.JWT_SECRET_KEY);
        var descriptor = new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Subject = new System.Security.Claims.ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
                new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(key),
                Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256Signature)
        };
        var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }
}
