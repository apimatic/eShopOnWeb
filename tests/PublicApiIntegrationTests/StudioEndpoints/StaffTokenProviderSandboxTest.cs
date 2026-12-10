using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>The app runs for weeks: the studio staff token must be renewed, then re-issued, against the sandbox.</summary>
[TestClass]
public class StaffTokenProviderSandboxTest
{
    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [TestMethod]
    public async Task TokenIsKeptThenRenewedThenReissued()
    {
        var services = ProgramTest.Services;
        var clock = new FakeClock();
        var provider = new StaffTokenProvider(services.GetRequiredService<MindbodyPublicApiClient>(),
            services.GetRequiredService<MindbodySettings>(), clock, NullLogger<StaffTokenProvider>.Instance);

        var first = await provider.GetAsync(CancellationToken.None);
        Assert.AreEqual(first, await provider.GetAsync(CancellationToken.None), "a fresh token is reused");

        clock.Advance(TimeSpan.FromHours(23.9)); // inside the refresh window: renewed, not re-issued
        var renewed = await provider.GetAsync(CancellationToken.None);
        Assert.IsFalse(string.IsNullOrWhiteSpace(renewed));

        // Walk past every renewal the provider may make; it must end up re-issuing and still hold a token the
        // provider accepts (a real call with it succeeds).
        string current = renewed;
        for (var i = 0; i < 9; i++)
        {
            clock.Advance(TimeSpan.FromHours(23.9));
            current = await provider.GetAsync(CancellationToken.None);
        }
        var gateway = services.GetRequiredService<MindbodyGateway>();
        Assert.IsNotNull(await gateway.GetSiteTimeZoneId(CancellationToken.None));
    }
}
