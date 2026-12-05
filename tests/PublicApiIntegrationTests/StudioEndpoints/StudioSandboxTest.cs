using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the real Mindbody sandbox (see StudioSandboxApp).</summary>
[TestClass]
public class StudioSandboxTest
{
    private static void RequireSandbox()
    {
        if (!StudioSandboxApp.Available) Assert.Inconclusive("The MINDBODY_* sandbox environment variables are not set.");
    }

    private static JsonElement Json(string body) => JsonDocument.Parse(body).RootElement;

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7Days()
    {
        RequireSandbox();
        var response = await StudioSandboxApp.NewClient().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var json = Json(await response.Content.ReadAsStringAsync());
        var from = DateOnly.Parse(json.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(json.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
        foreach (var c in json.GetProperty("classes").EnumerateArray())
        {
            var startText = c.GetProperty("startTime").GetString()!;
            var start = DateTimeOffset.Parse(startText);
            var end = DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!);
            Assert.IsTrue(end > start);
            Assert.IsTrue(startText.EndsWith("-08:00") || startText.EndsWith("-07:00"), "times carry the studio's UTC offset");
            if (c.TryGetProperty("trainer", out var trainer) && trainer.ValueKind == JsonValueKind.Object)
                Assert.IsFalse(trainer.TryGetProperty("email", out _), "shoppers never see a trainer's contact details");
        }
    }

    [TestMethod]
    public async Task SlotsCoverEveryDayOfTheRange()
    {
        RequireSandbox();
        var response = await StudioSandboxApp.NewClient().GetAsync("api/studio/slots?sessionTypeId=23&from=2026-12-14&to=2026-12-15");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = Json(await response.Content.ReadAsStringAsync()).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Any(s => s.GetProperty("startTime").GetString()!.StartsWith("2026-12-14")));
        Assert.IsTrue(slots.Any(s => s.GetProperty("startTime").GetString()!.StartsWith("2026-12-15")));
        var first = slots[0];
        Assert.AreEqual(TimeSpan.FromMinutes(30),
            DateTimeOffset.Parse(first.GetProperty("endTime").GetString()!) - DateTimeOffset.Parse(first.GetProperty("startTime").GetString()!));
    }

    [TestMethod]
    public async Task UnknownSessionTypeIsA404WithAReason()
    {
        RequireSandbox();
        var response = await StudioSandboxApp.NewClient().GetAsync("api/studio/slots?sessionTypeId=999999&from=2026-12-14&to=2026-12-15");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");
    }

    [TestMethod]
    public async Task TrainersCarryContactDetailsForAdministrators()
    {
        RequireSandbox();
        var response = await StudioSandboxApp.NewClient(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = Json(await response.Content.ReadAsStringAsync()).GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _) && trainers[0].TryGetProperty("mobilePhone", out _));
    }

    [TestMethod]
    public async Task ABookingThatCannotBeMadeIsA4xx()
    {
        RequireSandbox();
        var response = await StudioSandboxApp.NewClient(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/studio/class-bookings", Body("{\"classId\":1}"));
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, "got " + (int)response.StatusCode);
    }
}
