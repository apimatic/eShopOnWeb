using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The "connection fails" tests: Mindbody is pointed (through the Mindbody:BaseUrl override) at a local port nobody listens on, so
/// the SDK hits a genuine connection failure. No Mindbody response is invented anywhere.
/// </summary>
[TestClass]
public class StudioGatewayFaultTest
{
    private static ServiceProvider Build(string? baseUrl)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Mindbody:ApiKey"] = "placeholder-key",
            ["Mindbody:SiteId"] = "placeholder-site",
            ["Mindbody:Username"] = "placeholder-user",
            ["Mindbody:Password"] = "placeholder-password",
            ["Mindbody:BaseUrl"] = baseUrl
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddStudio(config);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private const string ClosedPort = "http://127.0.0.1:1";

    [TestMethod]
    public async Task AWriteWhoseConnectionFailsIsAnUnknownOutcomeNotAFailure()
    {
        using var provider = Build(ClosedPort);
        using var scope = provider.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<StudioGateway>();

        // AddClientToClass: the connection fails, so Mindbody may or may not have acted.
        await Assert.ThrowsExceptionAsync<StudioUnknownOutcomeException>(() => gateway.WriteAsync(
            (c, token) => c.Client.ClassApi.AddClientToClass(new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                Body = new MindbodyPublicApi.Models.AddClientToClassRequest { ClientId = "1", ClassId = 1 }
            }, c.Options, token), CancellationToken.None));
    }

    [TestMethod]
    public async Task AReadWhoseConnectionFailsIsAnUpstreamTimeoutWithRetryAdvice()
    {
        using var provider = Build(ClosedPort);
        using var scope = provider.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<StudioGateway>();

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gateway.ReadAsync(
            (c, token) => c.Client.SiteApi.GetLocations(new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
            {
                SiteId = c.SiteId, Authorization = c.Authorization
            }, c.Options, token), CancellationToken.None));
        Assert.AreEqual(504, ex.StatusCode);
        Assert.IsNotNull(ex.RetryAfter);
    }

    [TestMethod]
    public void TheHostRefusesToStartWithoutTheMindbodySettings()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mindbody:ApiKey"] = "placeholder-key",
            ["Mindbody:SiteId"] = " "
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddStudio(config);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<MindbodyOptions>>();
        var ex = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() => _ = options.Value);
        StringAssert.Contains(ex.Message, "Mindbody:SiteId");
        StringAssert.Contains(ex.Message, "Mindbody:Username");
        StringAssert.Contains(ex.Message, "Mindbody:Password");
        Assert.IsFalse(ex.Message.Contains("placeholder-key"), "values are never echoed");
    }

    [TestMethod]
    public void StudioTimesCarryTheStudiosRealOffsetAcrossDaylightSaving()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var winter = StudioTime.FromWall(new DateTime(2026, 12, 7, 7, 0, 0), zone);
        var summer = StudioTime.FromWall(new DateTime(2026, 7, 7, 7, 0, 0), zone);
        Assert.AreEqual(TimeSpan.FromHours(-8), winter.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), summer.Offset);

        // An offset-less wire value is parsed against the host's offset by the SDK: only the wall clock counts.
        var parsedOnAnotherHost = new DateTimeOffset(2026, 12, 7, 7, 0, 0, TimeSpan.FromHours(5));
        Assert.AreEqual(winter, StudioTime.FromWire(parsedOnAnotherHost, zone));

        Assert.AreEqual(new DateTime(2026, 12, 7, 7, 0, 0), StudioTime.ToWall(winter, zone));
        Assert.AreEqual(new DateOnly(2026, 12, 7), DateOnly.FromDateTime(StudioTime.ForDateFilter(new DateOnly(2026, 12, 7), zone).UtcDateTime));
    }
}
