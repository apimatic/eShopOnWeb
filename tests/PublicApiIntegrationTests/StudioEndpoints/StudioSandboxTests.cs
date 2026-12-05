using System;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Reads against the real Mindbody sandbox (no stubs). Inconclusive without the sandbox credentials.</summary>
[TestClass]
public class StudioSandboxTests
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$");

    private static async Task<JsonElement> GetAsync(string url, string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement;
    }

    [TestInitialize]
    public void RequireSandbox()
    {
        if (!ProgramTest.HasMindbodySandbox) Assert.Inconclusive("Mindbody sandbox credentials are not configured.");
    }

    [TestMethod]
    public async Task ClassesCarryIso8601TimesWithAnOffset()
    {
        var root = await GetAsync("api/studio/classes", ApiTokenHelper.GetNormalUserToken());
        var classes = root.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes in the next week");
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.ToString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!), c.ToString());
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task SlotsListEveryDayOfTheRange()
    {
        var root = await GetAsync("api/studio/slots?sessionTypeId=23&from=2026-12-14&to=2026-12-15", ApiTokenHelper.GetNormalUserToken());
        var slots = root.GetProperty("slots").EnumerateArray().ToList();
        Assert.AreEqual(2, slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().Count());
        Assert.IsTrue(slots.All(s => IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!)));
    }

    [TestMethod]
    public async Task TrainersShowContactDetailsToAdministrators()
    {
        var root = await GetAsync("api/studio/admin/trainers", ApiTokenHelper.GetAdminUserToken());
        var trainers = root.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("mobilePhone").ValueKind == JsonValueKind.String));
    }
}
