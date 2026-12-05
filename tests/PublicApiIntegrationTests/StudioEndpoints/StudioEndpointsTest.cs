using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Identity and role rules of the studio endpoints. These never reach Mindbody; the calls that do are
/// exercised against the Mindbody sandbox (credentials from the Mindbody: configuration section).
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    [DataTestMethod]
    [DataRow("GET", "api/studio/classes")]
    [DataRow("GET", "api/studio/slots?sessionTypeId=23&from=2030-01-01&to=2030-01-02")]
    [DataRow("POST", "api/studio/class-bookings")]
    [DataRow("POST", "api/studio/appointment-bookings")]
    [DataRow("DELETE", "api/studio/class-bookings/1")]
    [DataRow("DELETE", "api/studio/appointment-bookings/1")]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task RequiresAToken(string method, string url)
    {
        var client = ProgramTest.NewClient;
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task StaffEndpointsRefuseAShopper(string method, string url)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ARangeThatEndsBeforeItStartsIsRefusedWithAReason()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes?from=2030-02-01&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "must not be before");
    }
}
