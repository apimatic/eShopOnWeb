using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioUnitTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [TestMethod]
    public void MissingSettingsStopTheAppAndNameTheKeysNotTheValues()
    {
        var ex = Assert.ThrowsException<InvalidOperationException>(() => MindbodySettings.Load(Config(new() { ["Mindbody:ApiKey"] = "k" })));
        StringAssert.Contains(ex.Message, "Mindbody:SiteId");
        StringAssert.Contains(ex.Message, "Mindbody:Username");
        StringAssert.Contains(ex.Message, "Mindbody:Password");
        Assert.IsFalse(ex.Message.Contains("Mindbody:ApiKey"));
    }

    [TestMethod]
    public void BaseUrlIsOptional()
    {
        var all = new Dictionary<string, string?>
        {
            ["Mindbody:ApiKey"] = "a", ["Mindbody:SiteId"] = "-99", ["Mindbody:Username"] = "u", ["Mindbody:Password"] = "p", ["Mindbody:BaseUrl"] = " ",
        };
        Assert.IsNull(MindbodySettings.Load(Config(all)).BaseUrl);
        all["Mindbody:BaseUrl"] = "https://example.test/x";
        Assert.AreEqual("https://example.test/x", MindbodySettings.Load(Config(all)).BaseUrl);
    }

    [TestMethod]
    public void SiteTimesCarryTheSiteOffsetAcrossDaylightSaving()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        Assert.AreEqual("2026-12-06T10:30:00-08:00", SiteTime.Iso(new DateTime(2026, 12, 6, 10, 30, 0), la));
        Assert.AreEqual("2026-07-06T10:30:00-07:00", SiteTime.Iso(new DateTime(2026, 7, 6, 10, 30, 0), la));
    }

    private static CatalogContext NewContext(string db) =>
        new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(db).Options);

    [TestMethod]
    public async Task TheSameRequestTwiceRunsTheWriteOnceAndEveryCallerGetsTheResult()
    {
        var db = Guid.NewGuid().ToString();
        var calls = 0;

        Task<StudioClaims.Outcome> Run()
        {
            var claims = new StudioClaims(NewContext(db), NullLogger<StudioClaims>.Instance);
            return claims.RunAsync("class|a@b.c|1", "class", "a@b.c",
                work: async ct =>
                {
                    Interlocked.Increment(ref calls);
                    await Task.Delay(500, ct);
                    return new StudioClaims.Outcome("42", "{}");
                },
                settle: _ => Task.FromResult<StudioClaims.Outcome?>(null),
                stillValid: null, CancellationToken.None);
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Run()));
        Assert.AreEqual(1, calls);
        Assert.IsTrue(results.All(r => r.Result == "42"));
    }

    [TestMethod]
    public async Task ARefusedWriteReleasesTheClaimSoTheCallerCanTryAgain()
    {
        var db = Guid.NewGuid().ToString();
        var claims = new StudioClaims(NewContext(db), NullLogger<StudioClaims>.Instance);
        await Assert.ThrowsExceptionAsync<StudioException>(() => claims.RunAsync("k", "class", "c",
            work: _ => throw StudioException.Unprocessable("x", "refused"),
            settle: _ => Task.FromResult<StudioClaims.Outcome?>(null), stillValid: null, CancellationToken.None));

        var again = await new StudioClaims(NewContext(db), NullLogger<StudioClaims>.Instance).RunAsync("k", "class", "c",
            work: _ => Task.FromResult(new StudioClaims.Outcome("7", null)),
            settle: _ => Task.FromResult<StudioClaims.Outcome?>(null), stillValid: null, CancellationToken.None);
        Assert.AreEqual("7", again.Result);
    }

    [TestMethod]
    public async Task AnUnknownOutcomeIsSettledByReReadingBeforeAnythingIsReported()
    {
        var claims = new StudioClaims(NewContext(Guid.NewGuid().ToString()), NullLogger<StudioClaims>.Instance);
        var outcome = await claims.RunAsync("k", "class", "c",
            work: _ => throw new UnknownOutcomeException(new TimeoutException()),
            settle: _ => Task.FromResult<StudioClaims.Outcome?>(new StudioClaims.Outcome("9", null)),
            stillValid: null, CancellationToken.None);
        Assert.AreEqual("9", outcome.Result);
    }
}
