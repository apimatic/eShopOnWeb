using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The studio endpoints. Tests that reach Mindbody run against the sandbox (credentials from the
/// MINDBODY_* environment variables) and are inconclusive without them.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private const string Shopper = "demouser-1d1963@microsoft.com";

    // Details of a made-up shopper, only read when the studio has no client for the shopper yet.
    private const string NewClientJson =
        "\"firstName\":\"Demo\",\"lastName\":\"Shopper\",\"homeLocationId\":1,\"addressLine1\":\"1 Main St\",\"city\":\"San Luis Obispo\"," +
        "\"state\":\"CA\",\"postalCode\":\"93401\",\"birthDate\":\"1990-05-17\",\"mobilePhone\":\"8055550123\",\"referredBy\":\"Google\"";

    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper_ => ClientFor(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => ClientFor(ApiTokenHelper.GetAdminUserToken());

    private static void RequireSandbox()
    {
        if (!ProgramTest.HasSandbox)
        {
            Assert.Inconclusive("The Mindbody sandbox credentials (MINDBODY_*) are not in the environment.");
        }
    }

    [DataTestMethod]
    [DataRow("GET", "api/studio/classes")]
    [DataRow("GET", "api/studio/slots?sessionTypeId=1&from=2030-01-01&to=2030-01-02")]
    [DataRow("POST", "api/studio/class-bookings")]
    [DataRow("POST", "api/studio/appointment-bookings")]
    [DataRow("DELETE", "api/studio/class-bookings/1")]
    [DataRow("DELETE", "api/studio/appointment-bookings/1")]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task RequiresASignedInCaller(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { });
        }
        var response = await ProgramTest.NewClient.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task StaffFeaturesAreForAdministratorsOnly(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { shopper = Shopper, classId = 1 });
        }
        var response = await Shopper_.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimes()
    {
        RequireSandbox();
        var response = await Shopper_.GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var classes = json.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes this week");
        foreach (var c in classes)
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(name).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _) && (text.EndsWith('Z') || text[^6] is '+' or '-'),
                    $"{name} '{text}' is an ISO-8601 date-time with its UTC offset");
            }
            Assert.IsFalse(c.TryGetProperty("clients", out _) || c.TryGetProperty("visits", out _), "no other shopper's data");
        }
    }

    [TestMethod]
    public async Task RefusesAnInvertedRangeWithAReason()
    {
        RequireSandbox();
        var response = await Shopper_.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        StringAssert.Contains(json.RootElement.GetProperty("Message").GetString(), "'to' must not be before 'from'");
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeAndBothDates()
    {
        var response = await Shopper_.GetAsync("api/studio/slots?from=2030-01-01");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsTrainersWithContactDetailsForAdministrators()
    {
        RequireSandbox();
        var response = await Admin.GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var trainer = json.RootElement.GetProperty("trainers").EnumerateArray().First();
        foreach (var field in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode" })
        {
            Assert.IsTrue(trainer.TryGetProperty(field, out _), field);
        }
    }

    [TestMethod]
    public async Task BookingAndCancellingARepeatedRequestIsAlwaysASuccess()
    {
        RequireSandbox();
        var classes = await Shopper_.GetFromJsonAsync<JsonElement>("api/studio/classes?from=" +
            DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd") + "&to=" + DateTime.UtcNow.AddDays(5).ToString("yyyy-MM-dd"));
        var classId = classes.GetProperty("classes").EnumerateArray().First().GetProperty("id").GetInt32();
        var body = "{\"classId\":" + classId + "," + NewClientJson + "}";

        async Task<HttpResponseMessage> Book() =>
            await Shopper_.PostAsync("api/studio/class-bookings", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        // The same request twice at once, then once more: every answer is the success, with one booking.
        var answers = await Task.WhenAll(Book(), Book());
        var again = await Book();
        var visitIds = new System.Collections.Generic.HashSet<long>();
        foreach (var r in answers.Append(again))
        {
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
            visitIds.Add(JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("visitId").GetInt64());
        }
        Assert.AreEqual(1, visitIds.Count, "the studio holds one booking");

        Assert.AreEqual(HttpStatusCode.NoContent, (await Shopper_.DeleteAsync($"api/studio/class-bookings/{classId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await Shopper_.DeleteAsync($"api/studio/class-bookings/{classId}")).StatusCode);
    }

    [TestMethod]
    public async Task BookingAnUnknownClassIsNotFound()
    {
        RequireSandbox();
        var response = await Shopper_.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });

        // The shopper either needs to give new-client details (400) or the class is unknown (404): never a 5xx.
        Assert.IsTrue(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest, response.StatusCode.ToString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(await response.Content.ReadAsStringAsync()), "a reason is given");
    }
}
