using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioClaimsAndClockTest
{
    private static StudioClaims NewClaims()
    {
        var services = new ServiceCollection();
        var name = Guid.NewGuid().ToString();
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(name));
        return new StudioClaims(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<StudioClaims>.Instance);
    }

    [TestMethod]
    public async Task TwoIdenticalRequestsAtTheSameMomentCallMindbodyOnceAndBothGetTheSameAnswer()
    {
        var claims = NewClaims();
        var calls = 0;
        Task<string> Run() => claims.RunOnceAsync("class:1:2", "{}", StudioClaims.ReplayWindow,
            async ct => { Interlocked.Increment(ref calls); await Task.Delay(600, ct); return "{\"bookingId\":7}"; },
            (_, _) => Task.FromResult<string?>(null), CancellationToken.None);

        var results = await Task.WhenAll(Run(), Run(), Run());

        Assert.AreEqual(1, calls);
        Assert.IsTrue(results.All(r => r == "{\"bookingId\":7}"));
    }

    [TestMethod]
    public async Task AWriteWhoseConnectionFailsIsSettledByReReadingMindbodyNotReportedAsFailed()
    {
        var claims = NewClaims();
        var result = await claims.RunOnceAsync("appt:1:2:x", "{\"ref\":1}", StudioClaims.ReplayWindow,
            _ => throw new StudioAmbiguousWriteException("no answer", new Exception()),
            (reference, _) => Task.FromResult<string?>("{\"bookingId\":9}"), CancellationToken.None);

        Assert.AreEqual("{\"bookingId\":9}", result);
        Assert.AreEqual("Succeeded", (await claims.ReadAsync("appt:1:2:x", CancellationToken.None))!.Status);
    }

    [TestMethod]
    public async Task AnUnreadableOutcomeIsRecordedAsUnknownAndLaterSettledByTheNextRequest()
    {
        var claims = NewClaims();
        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => claims.RunOnceAsync("k", "{\"ref\":1}", null,
            _ => throw new StudioAmbiguousWriteException("no answer", new Exception()),
            (_, _) => throw StudioException.Unavailable("cannot read"), CancellationToken.None));
        Assert.AreEqual(409, ex.Status);
        Assert.AreEqual("Unknown", (await claims.ReadAsync("k", CancellationToken.None))!.Status);

        var again = await claims.RunOnceAsync("k", "{\"ref\":1}", null, _ => Task.FromResult("never"),
            (_, _) => Task.FromResult<string?>("{\"bookingId\":3}"), CancellationToken.None);
        Assert.AreEqual("{\"bookingId\":3}", again);
    }

    [TestMethod]
    public async Task ARefusedWriteReleasesItsClaimSoTheCallerCanAskAgain()
    {
        var claims = NewClaims();
        await Assert.ThrowsExceptionAsync<StudioException>(() => claims.RunOnceAsync("r", "{}", null,
            _ => throw StudioException.Unprocessable("full"), (_, _) => Task.FromResult<string?>(null), CancellationToken.None));
        Assert.IsNull(await claims.ReadAsync("r", CancellationToken.None));
    }

    [TestMethod]
    public void TimesCarryTheStudiosRealOffsetAcrossDaylightSavingChanges()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        Assert.AreEqual(TimeSpan.FromHours(-8), SiteClock.Resolve(new DateTime(2026, 12, 7, 10, 0, 0), la)!.Value.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), SiteClock.Resolve(new DateTime(2026, 7, 7, 10, 0, 0), la)!.Value.Offset);
        // 02:30 does not exist on 2027-03-14: skipped as a slot, moved forward otherwise
        Assert.IsNull(SiteClock.Resolve(new DateTime(2027, 3, 14, 2, 30, 0), la, skipGap: true));
        Assert.AreEqual(3, SiteClock.Resolve(new DateTime(2027, 3, 14, 2, 30, 0), la)!.Value.Hour);
        // 01:30 happens twice on 2026-11-01: the earlier one
        Assert.AreEqual(TimeSpan.FromHours(-7), SiteClock.Resolve(new DateTime(2026, 11, 1, 1, 30, 0), la)!.Value.Offset);
    }

    [TestMethod]
    public void AProviderValueKeepsItsWallClockWhateverOffsetTheSdkLabelledItWith()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        foreach (var label in new[] { TimeSpan.Zero, TimeSpan.FromHours(5), TimeSpan.FromHours(-8) })
        {
            var r = SiteClock.FromProvider(new DateTimeOffset(2026, 12, 5, 7, 0, 0, label), la);
            Assert.AreEqual("2026-12-05T07:00:00-08:00", r.ToString("yyyy-MM-ddTHH:mm:sszzz"));
        }
    }

    [TestMethod]
    public void MissingOrBlankCredentialPartsStopTheHost()
    {
        var validator = new MindbodySettingsValidator();
        Assert.IsTrue(validator.Validate(null, new MindbodySettings { ApiKey = "a", SiteId = "1", Username = "u", Password = "p" }).Succeeded);
        Assert.IsFalse(validator.Validate(null, new MindbodySettings { ApiKey = "a", SiteId = "1", Username = "u", Password = " " }).Succeeded);
        Assert.IsFalse(validator.Validate(null, new MindbodySettings { ApiKey = "a", SiteId = "1", Username = "u", Password = "p", BaseUrl = "not a url" }).Succeeded);
    }
}
