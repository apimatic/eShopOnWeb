using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Access rules and input checks of the studio routes; none of these reaches Mindbody.</summary>
[TestClass]
public class StudioAccessTests
{
    private static HttpClient ClientWith(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [DataTestMethod]
    [DataRow("GET", "api/studio/classes")]
    [DataRow("GET", "api/studio/slots?sessionTypeId=1&from=2026-12-01&to=2026-12-02")]
    [DataRow("POST", "api/studio/class-bookings")]
    [DataRow("POST", "api/studio/appointment-bookings")]
    [DataRow("DELETE", "api/studio/class-bookings/1")]
    [DataRow("DELETE", "api/studio/appointment-bookings/1")]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task Every_studio_route_needs_a_signed_in_caller(string method, string route)
    {
        var response = await ClientWith(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), route));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task Staff_routes_refuse_a_shopper(string method, string route)
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken())
            .SendAsync(new HttpRequestMessage(new HttpMethod(method), route));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task Slots_without_a_session_type_is_a_400_with_a_reason()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("api/studio/slots?from=2026-12-01&to=2026-12-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "sessionTypeId");
    }

    [TestMethod]
    public async Task Admin_booking_without_a_class_is_a_400_with_a_reason()
    {
        var response = await ClientWith(ApiTokenHelper.GetAdminUserToken()).PostAsync("api/studio/admin/class-bookings",
            new StringContent("{\"shopper\":\"someone@example.com\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "classId");
    }
}
