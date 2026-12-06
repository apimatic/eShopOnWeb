using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ClientFor(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    [DataTestMethod]
    [DataRow("GET", "/api/studio/classes")]
    [DataRow("GET", "/api/studio/slots?sessionTypeId=200&from=2030-01-01&to=2030-01-02")]
    [DataRow("POST", "/api/studio/class-bookings")]
    [DataRow("POST", "/api/studio/appointment-bookings")]
    [DataRow("DELETE", "/api/studio/class-bookings/1")]
    [DataRow("DELETE", "/api/studio/appointment-bookings/1")]
    [DataRow("GET", "/api/studio/admin/trainers")]
    [DataRow("POST", "/api/studio/admin/class-bookings")]
    public async Task RequiresSignIn(string method, string url)
    {
        var response = await ClientFor(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow("GET", "/api/studio/admin/trainers")]
    [DataRow("POST", "/api/studio/admin/class-bookings")]
    public async Task StaffFeaturesAreForAdministratorsOnly(string method, string url)
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ARangeEndingBeforeItStartsIsRefusedWithAReason()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes?from=2030-01-09&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "'to'".Replace("'", "\\u0027"));
    }

    /// <summary>Runs against the Mindbody sandbox (settings come from user-secrets).</summary>
    [TestMethod]
    public async Task ClassTimesCarryTheirUtcOffset()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(name).GetString()!;
                StringAssert.Matches(text, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?([+-]\d\d:\d\d|Z)$"));
            }
        }
    }

    [TestMethod]
    public void SettingsMustBeComplete()
    {
        var settings = new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = " " };
        var ex = Assert.ThrowsException<InvalidOperationException>(settings.Validate);
        StringAssert.Contains(ex.Message, "Mindbody:Password");
        Assert.IsFalse(ex.Message.Contains("\"k\""));
    }

    [TestMethod]
    public void BaseUrlIsOptionalButMustBeAbsoluteWhenSet()
    {
        var ok = new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" };
        ok.Validate();
        ok.BaseUrl = "not a url";
        Assert.ThrowsException<InvalidOperationException>(ok.Validate);
    }
}
