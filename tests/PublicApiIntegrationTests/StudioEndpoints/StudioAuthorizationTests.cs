using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioAuthorizationTests
{
    private static HttpRequestMessage Request(HttpMethod method, string url, string? token)
    {
        var request = new HttpRequestMessage(method, url);
        if (method != HttpMethod.Get && method != HttpMethod.Delete)
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    [DataTestMethod]
    [DataRow("GET", "api/studio/classes")]
    [DataRow("GET", "api/studio/slots?sessionTypeId=1&from=2026-01-01&to=2026-01-02")]
    [DataRow("POST", "api/studio/class-bookings")]
    [DataRow("POST", "api/studio/appointment-bookings")]
    [DataRow("DELETE", "api/studio/class-bookings/1")]
    [DataRow("DELETE", "api/studio/appointment-bookings/1")]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task AnonymousCallersAreRefused(string method, string url)
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(new HttpMethod(method), url, null));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task StaffFeaturesAreForAdministratorsOnly(string method, string url)
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(new HttpMethod(method), url, ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ABackwardsRangeIsRefusedWithAReason()
    {
        if (!ProgramTest.HasMindbodySandbox) Assert.Inconclusive("Mindbody sandbox credentials are not configured.");
        var response = await ProgramTest.NewClient.SendAsync(
            Request(HttpMethod.Get, "api/studio/classes?from=2026-12-10&to=2026-12-01", ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "invalid_range");
    }
}
