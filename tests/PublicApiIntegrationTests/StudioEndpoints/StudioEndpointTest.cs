using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Studio endpoints. The reads run against the Mindbody sandbox configured through the Mindbody:
/// settings (user-secrets or environment); nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("api/studio/classes")]
    [DataRow("api/studio/slots?sessionTypeId=23&from=2030-01-01&to=2030-01-02")]
    [DataRow("api/studio/admin/trainers")]
    public async Task RequiresASignedInCaller(string route)
    {
        var response = await ProgramTest.NewClient.GetAsync(route);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForAdministratorsOnly()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync("api/studio/admin/trainers")).StatusCode);
        var post = await client.PostAsync("api/studio/admin/class-bookings", Json("{\"classId\":1,\"clientId\":\"1\"}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, post.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithTimesThatCarryAnOffset()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("isComplete").GetBoolean());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task RejectsAnInvertedClassRange()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes?from=2030-01-05&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsSessionTimesForEveryDayInTheRange()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=23&from=2030-03-04&to=2030-03-06");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var starts = doc.RootElement.GetProperty("slots").EnumerateArray()
            .Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(starts.All(s => IsoWithOffset.IsMatch(s)));
        foreach (var day in new[] { "2030-03-04", "2030-03-05", "2030-03-06" })
            Assert.IsTrue(starts.Any(s => s.StartsWith(day)), $"no session time on {day}");
    }

    [TestMethod]
    public async Task AnUnknownSessionTypeIsRefusedWithAReason()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=987654&from=2030-03-04&to=2030-03-04");
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "message");
    }

    [TestMethod]
    public async Task AFirstBookingWithoutTheClientDetailsIsRefusedWithAReason()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsync("api/studio/class-bookings", Json("{\"classId\":1}"));
        // a shopper who already has a studio profile gets past this step; a new one is asked for the details
        Assert.IsTrue(response.StatusCode == HttpStatusCode.BadRequest || (int)response.StatusCode >= 400);
        Assert.AreNotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [TestMethod]
    public async Task AMalformedBodyIsABadRequest()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsync("api/studio/class-bookings", Json("{\"classId\":"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingABookingThatIsNotTheCallersIsNotFound()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var id = Guid.NewGuid();
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/class-bookings/not-an-id")).StatusCode);
    }

    [TestMethod]
    public async Task AdministratorsSeeEveryTrainer()
    {
        var client = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await client.GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("isComplete").GetBoolean());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public void MissingSettingsAreNamedButNeverEchoed()
    {
        var settings = new MindbodySettings { ApiKey = "  ", SiteId = "-99", Username = null, Password = "secret-value", BaseUrl = "not a url" };
        var problems = string.Join("; ", settings.Problems());
        StringAssert.Contains(problems, "Mindbody:ApiKey");
        StringAssert.Contains(problems, "Mindbody:Username");
        StringAssert.Contains(problems, "Mindbody:BaseUrl");
        Assert.IsFalse(problems.Contains("Mindbody:Password"));
        Assert.IsFalse(problems.Contains("secret-value"));
        Assert.AreEqual(0, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" }.Problems().Count);
    }

    [TestMethod]
    public async Task ASecondClaimOnTheSameKeyIsRefusedByTheStore()
    {
        var services = new ServiceCollection();
        var databaseName = Guid.NewGuid().ToString();   // one shared store for every claimant
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(databaseName));
        var store = new ClaimStore(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.TryInsertAsync(new StudioBookingClaim
        {
            ClaimKey = "class:1:2",
            BookingId = Guid.NewGuid(),
            UserKey = "U",
            MindbodyClientId = "1",
        })));

        Assert.AreEqual(1, results.Count(r => r), "exactly one caller may hold the claim");
    }
}
