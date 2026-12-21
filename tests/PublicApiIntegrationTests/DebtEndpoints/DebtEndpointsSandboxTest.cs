using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SpinwheelApi;
using SpinwheelApi.Models;
using SpinwheelApi.Requests.Connect;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Drives the debt endpoints end to end against the Spinwheel sandbox (nothing is stubbed). Each test signs in as its
/// own shopper so tests do not share links.
/// </summary>
[TestClass]
public class DebtEndpointsSandboxTest
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task RequiresASignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/debts");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AnUnlinkedShopperIsToldToLinkFirst()
    {
        var client = ClientFor(NewShopper());

        var list = await client.GetAsync("api/debts");
        var refresh = await client.PostAsync("api/debts/refresh", null);

        Assert.AreEqual(HttpStatusCode.Conflict, list.StatusCode);
        StringAssert.Contains(await Reason(list), "Link your Spinwheel user first");
        Assert.AreEqual(HttpStatusCode.Conflict, refresh.StatusCode);
    }

    [TestMethod]
    public async Task LinkingAUserSpinwheelDoesNotKnowIs404()
    {
        var client = ClientFor(NewShopper());

        var response = await client.PutAsync("api/debts/link", Json(new { userId = Guid.NewGuid().ToString() }));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await Reason(response), "Spinwheel has no user with this ID");
    }

    [TestMethod]
    public async Task LinkingSomethingThatIsNotAUserIdIs400WithSpinwheelsReason()
    {
        var client = ClientFor(NewShopper());

        var response = await client.PutAsync("api/debts/link", Json(new { userId = "not-a-user-id" }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await Reason(response), "Spinwheel rejected the request");
    }

    [TestMethod]
    public async Task ALinkedShopperWorksOnTheirOwnSpinwheelUser()
    {
        var userId = await ConnectSandboxUserAsync();
        var shopper = ClientFor(NewShopper());

        // Linking is safe to repeat: the app's retries all succeed.
        var links = await Task.WhenAll(
            shopper.PutAsync("api/debts/link", Json(new { userId })),
            shopper.PutAsync("api/debts/link", Json(new { userId })));
        var again = await shopper.PutAsync("api/debts/link", Json(new { userId }));
        Assert.IsTrue(Array.TrueForAll(links, r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);

        // The same Spinwheel user cannot be claimed by another shopper, and the shopper cannot switch users.
        var other = await ClientFor(NewShopper()).PutAsync("api/debts/link", Json(new { userId }));
        Assert.AreEqual(HttpStatusCode.Conflict, other.StatusCode);
        var switchUser = await shopper.PutAsync("api/debts/link", Json(new { userId = Guid.NewGuid().ToString() }));
        Assert.AreEqual(HttpStatusCode.Conflict, switchUser.StatusCode);

        // Feature 1: the list comes back (this sandbox user has no Debt Profile yet, so it is empty).
        var list = await shopper.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
        using (var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
        {
            Assert.AreEqual(JsonValueKind.Array, doc.RootElement.GetProperty("debts").ValueKind);
        }

        // Feature 2: a debt Spinwheel does not know is 404 with a reason.
        var details = await shopper.PutAsync("api/debts/unknown-debt/details", Json(new { accountNumber = "123456789" }));
        Assert.AreEqual(HttpStatusCode.NotFound, details.StatusCode);
        StringAssert.Contains(await Reason(details), "Spinwheel does not know this debt");

        // Feature 3: every debt sent gets its line; one bad debt does not fail the request.
        var payable = await shopper.PostAsync("api/debts/payable", Json(new
        {
            debts = new object[]
            {
                new { debtId = "unknown-1", accountNumber = "123456789" },
                new { debtId = "unknown-2", cardExpiry = "01/2031" },
            },
        }));
        Assert.AreEqual(HttpStatusCode.OK, payable.StatusCode);
        using (var doc = JsonDocument.Parse(await payable.Content.ReadAsStringAsync()))
        {
            var debts = doc.RootElement.GetProperty("debts");
            Assert.AreEqual(2, debts.GetArrayLength());
            foreach (var debt in debts.EnumerateArray())
            {
                Assert.IsFalse(debt.GetProperty("saved").GetBoolean());
                Assert.IsFalse(debt.GetProperty("canBePaid").GetBoolean());
                Assert.IsFalse(string.IsNullOrEmpty(debt.GetProperty("reason").GetString()));
            }
        }

        // Feature 4: with no debt that supports a refresh, 409 and "nothing to refresh".
        var refresh = await shopper.PostAsync("api/debts/refresh", null);
        Assert.AreEqual(HttpStatusCode.Conflict, refresh.StatusCode);
        StringAssert.Contains(await Reason(refresh), "nothing to refresh");
    }

    [TestMethod]
    public async Task MalformedPayableRequestsAre400()
    {
        var userId = await ConnectSandboxUserAsync();
        var shopper = ClientFor(NewShopper());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PutAsync("api/debts/link", Json(new { userId }))).StatusCode);

        var empty = await shopper.PostAsync("api/debts/payable", Json(new { debts = Array.Empty<object>() }));
        var noId = await shopper.PostAsync("api/debts/payable", Json(new[] { new { accountNumber = "1" } }));

        Assert.AreEqual(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, noId.StatusCode);
    }

    // ------------------------------------------------------------------ helpers

    private static string NewShopper() => $"shopper-{Guid.NewGuid():N}@example.com";

    private static HttpClient ClientFor(string shopper)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(shopper));
        return client;
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body, Web), Encoding.UTF8, "application/json");

    private static async Task<string> Reason(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("reason").GetString() ?? string.Empty;
    }

    /// <summary>
    /// Test setup standing in for "connected outside eShopOnWeb": starts a Spinwheel sandbox SMS connection, which
    /// creates a real sandbox user. The number is in the reserved fictional 555-01XX range, so no one is texted.
    /// </summary>
    private static async Task<string> ConnectSandboxUserAsync()
    {
        var spinwheel = ProgramTest.Services.GetRequiredService<SpinwheelApiClient>();
        var phone = $"+1202555{Random.Shared.Next(100, 200):D4}";
        var response = await spinwheel.Connect.ConnectWithSms(new ConnectWithSmsRequest
        {
            Body = new ConnectSmsRequest
            {
                PhoneNumber = phone,
                DateOfBirth = "1967-06-08",
                ExtUserId = $"eshop-test-{Guid.NewGuid()}",
                Audit = new AuditRequest { ConsentTimestamp = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:ssZ") },
            },
        });
        return response.Data.UserId;
    }
}
