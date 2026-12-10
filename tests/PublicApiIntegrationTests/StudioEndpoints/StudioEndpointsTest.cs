using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [DataTestMethod]
    [DataRow("GET", "api/studio/classes")]
    [DataRow("GET", "api/studio/slots?sessionTypeId=1&from=2030-01-01&to=2030-01-02")]
    [DataRow("DELETE", "api/studio/class-bookings/1")]
    [DataRow("DELETE", "api/studio/appointment-bookings/1")]
    [DataRow("GET", "api/studio/admin/trainers")]
    public async Task RequireSignIn(string method, string url)
    {
        var response = await Client(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow("GET", "api/studio/admin/trainers", null)]
    [DataRow("POST", "api/studio/admin/class-bookings", "{\"shopper\":\"a@b.c\",\"classId\":1}")]
    public async Task AdminRoutesRefuseShoppers(string method, string url, string? body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (body != null) request.Content = Json(body);
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedASessionType()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassBookingNeedsAClass()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/class-bookings", Json("{}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesAreListedWithOffsetTimes_AgainstTheSandbox()
    {
        if (!ProgramTest.HasSandbox) Assert.Inconclusive("Mindbody sandbox credentials are not in the environment.");
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            Assert.IsTrue(System.DateTimeOffset.TryParse(c.GetProperty("startTime").GetString(), out _));
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"[+-]\d\d:\d\d$"));
        }
    }

    [TestMethod]
    public async Task TrainersAreForAdministrators_AgainstTheSandbox()
    {
        if (!ProgramTest.HasSandbox) Assert.Inconclusive("Mindbody sandbox credentials are not in the environment.");
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }
}
