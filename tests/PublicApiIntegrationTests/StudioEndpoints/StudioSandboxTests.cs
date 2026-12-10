using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Read-only checks against the Mindbody sandbox. The credentials come from the MINDBODY_* environment variables
/// (never from a file); without them the tests are inconclusive rather than faked.
/// </summary>
[TestClass]
public class StudioSandboxTests
{
    private static WebApplicationFactory<Program>? _factory;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        var apiKey = Environment.GetEnvironmentVariable("MINDBODY_API_KEY");
        var siteId = Environment.GetEnvironmentVariable("MINDBODY_SITE_ID");
        var user = Environment.GetEnvironmentVariable("MINDBODY_USERNAME");
        var password = Environment.GetEnvironmentVariable("MINDBODY_PASSWORD");
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(siteId) ||
            string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password))
            return;
        _factory = ProgramTest.Create(apiKey, siteId, user, password);
    }

    private static HttpClient Client(string token)
    {
        if (_factory is null)
            Assert.Inconclusive("MINDBODY_* environment variables are not set.");
        var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task Classes_default_range_returns_future_classes_with_offset_times()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes this week");
        foreach (var c in classes)
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(name).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _), $"{name} '{text}' is ISO-8601 with an offset");
                Assert.IsTrue(text.EndsWith("-08:00") || text.EndsWith("-07:00"), $"{text} carries the studio's offset");
            }
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!, CultureInfo.InvariantCulture) > DateTimeOffset.UtcNow,
                "a class that has started cannot be attended");
        }
    }

    [TestMethod]
    public async Task Classes_range_longer_than_the_cap_is_refused()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2027-01-01&to=2027-06-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Slots_use_the_offset_of_each_day_and_the_session_types_length()
    {
        // 214 is a sandbox appointment session type (90 minutes) whose grid runs every 5 minutes from 05:00.
        var spring = await Slots(214, "2027-03-13", "2027-03-14");
        Assert.IsTrue(spring.Any(s => s.Start.Offset == TimeSpan.FromHours(-8)), "13 March 2027 is standard time");
        Assert.IsTrue(spring.Any(s => s.Start.Offset == TimeSpan.FromHours(-7)), "14 March 2027 is daylight time");
        Assert.IsTrue(spring.All(s => s.End - s.Start == TimeSpan.FromMinutes(90)));
    }

    private static async Task<(DateTimeOffset Start, DateTimeOffset End)[]> Slots(int sessionTypeId, string from, string to)
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .GetAsync($"api/studio/slots?sessionTypeId={sessionTypeId}&from={from}&to={to}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("slots").EnumerateArray()
            .Select(s => (DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!, CultureInfo.InvariantCulture),
                          DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!, CultureInfo.InvariantCulture)))
            .ToArray();
    }

    [TestMethod]
    public async Task Slots_for_a_class_session_type_are_refused()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("api/studio/slots?sessionTypeId=4&from=2027-03-14&to=2027-03-14");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task Trainers_for_an_administrator_include_contact_details()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("mobilePhone").ValueKind == JsonValueKind.String ||
                                        t.GetProperty("address").ValueKind == JsonValueKind.String));
    }
}
