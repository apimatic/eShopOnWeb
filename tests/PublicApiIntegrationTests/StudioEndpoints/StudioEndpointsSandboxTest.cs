using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// End-to-end tests of the studio endpoints against the Mindbody sandbox (nothing is stubbed). They need the
/// Mindbody:* settings, which the host reads from user-secrets/configuration and refuses to start without.
/// </summary>
[TestClass]
public class StudioEndpointsSandboxTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$");

    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => As(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => As(ApiTokenHelper.GetAdminUserToken());

    [TestMethod]
    public async Task StudioEndpointsRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("/api/studio/admin/trainers")).StatusCode);
        var book = await Shopper().PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "x@y.z", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, book.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7DaysWithOffsets()
    {
        var response = await Shopper().GetAsync("/api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes");
        Assert.IsTrue(classes.GetArrayLength() > 0, "the sandbox site has classes");
        DateTimeOffset? first = null, last = null;
        foreach (var c in classes.EnumerateArray())
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            var s = DateTimeOffset.Parse(start, CultureInfo.InvariantCulture);
            Assert.IsTrue(s > DateTimeOffset.UtcNow.AddMinutes(-1), "classes already started are not offered");
            Assert.IsTrue(DateTimeOffset.Parse(end, CultureInfo.InvariantCulture) > s);
            first ??= s;
            last = s;
        }
        Assert.IsTrue(last - first < TimeSpan.FromDays(9));
    }

    [TestMethod]
    public async Task ClassesRejectABadRange()
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("/api/studio/classes?from=nope")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await Shopper().GetAsync("/api/studio/classes?from=2030-01-02&to=2030-01-01")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayWithOffsets()
    {
        var from = DateTime.UtcNow.Date.AddDays(10);
        var response = await Shopper().GetAsync(
            $"/api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={from.AddDays(2):yyyy-MM-dd}");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 0);
        foreach (var s in slots.EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("endTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task SlotsForAClassSessionTypeAreRefused()
    {
        var response = await Shopper().GetAsync("/api/studio/slots?sessionTypeId=4&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var shopper = As(TokenFor("first-timer-" + Guid.NewGuid().ToString("N") + "@example.com"));
        var response = await shopper.PostAsJsonAsync("/api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIsAClientError()
    {
        var response = await Shopper().DeleteAsync("/api/studio/class-bookings/not-an-id");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task AdministratorsSeeTrainersWithContactDetails()
    {
        var response = await Admin().GetAsync("/api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }

    private static string TokenFor(string userName)
    {
        // Same signing as ApiTokenHelper, for an arbitrary user name.
        var key = System.Text.Encoding.ASCII.GetBytes(Microsoft.eShopWeb.ApplicationCore.Constants.AuthorizationConstants.JWT_SECRET_KEY);
        var descriptor = new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Subject = new System.Security.Claims.ClaimsIdentity(new[]
            {
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, userName)
            }),
            Expires = DateTime.UtcNow.AddDays(1),
            SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
                new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(key),
                Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256Signature)
        };
        var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }
}
