using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioTests
{
    private static HttpClient Authed(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    // ------------------------------------------------------------------ authorization boundaries (no Mindbody traffic)

    [TestMethod]
    public async Task ShopperRoutesNeedAJwt()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/slots?sessionTypeId=1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("api/studio/class-bookings/abc")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForAdministratorsOnly()
    {
        var shopper = Authed(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        var post = await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, post.StatusCode);
    }

    [TestMethod]
    public async Task BadRangeAnswers400WithAReason()
    {
        var shopper = Authed(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
            Assert.Inconclusive("The Mindbody sandbox is not reachable from here.");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "message");
    }

    // ------------------------------------------------------------------ the sandbox

    [TestMethod]
    public async Task ClassesComeBackWithUtcOffsets()
    {
        var shopper = Authed(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.GetAsync("api/studio/classes");
        if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
            Assert.Inconclusive("The Mindbody sandbox is not reachable from here.");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            foreach (var key in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(key).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _), text);
                Assert.IsTrue(text.EndsWith('Z') || text[^6] is '+' or '-', $"no UTC offset in {text}");
            }
        }
    }

    // ------------------------------------------------------------------ claims: the store refuses the second claim

    [TestMethod]
    public async Task SecondBookingClaimIsRefusedByTheStore()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase("claims-" + Guid.NewGuid()).Options;
        await using var first = new CatalogContext(options);
        await using var second = new CatalogContext(options);
        StudioBooking Claim() => new() { Id = "same", ShopperKey = "a", Kind = "class", State = StudioStates.Pending };

        first.StudioBookings.Add(Claim());
        await first.SaveChangesAsync();
        second.StudioBookings.Add(Claim());
        var refusal = await Assert.ThrowsExceptionAsync<ArgumentException>(() => second.SaveChangesAsync());
        Assert.IsTrue(StudioService.IsClaimRefusal(refusal), "the service must recognise the in-memory store's refusal");
    }

    // ------------------------------------------------------------------ unknown outcome: the connection fails mid-write

    private sealed class FailingWrites : HttpMessageHandler
    {
        public int WriteAttempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("usertoken/issue"))
            {
                var json = $"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"t\",\"Expires\":\"{DateTime.UtcNow.AddHours(24):O}\"}}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
            }
            Interlocked.Increment(ref WriteAttempts);
            throw new HttpRequestException("connection reset");
        }
    }

    [TestMethod]
    public async Task ALostConnectionOnAWriteIsAnUnknownOutcomeAndIsNotResent()
    {
        var handler = new FailingWrites();
        var client = new MindbodyPublicApiClient(new HttpClient(handler), new MindbodyPublicApiClientOptions { ApiKey = "k" });
        var gateway = new MindbodyGateway(client,
            Options.Create(new MindbodyOptions { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" }),
            new MemoryCache(new MemoryCacheOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MindbodyGateway>.Instance, TimeProvider.System);

        await Assert.ThrowsExceptionAsync<StudioUnknownOutcomeException>(() => gateway.AddClientToClassAsync("c", 1, CancellationToken.None));
        Assert.AreEqual(1, handler.WriteAttempts, "a write must never be resent by the SDK");
    }
}
