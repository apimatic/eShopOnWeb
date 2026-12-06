using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;

namespace PublicApiIntegrationTests.StudioTests;

[TestClass]
public class SiteClockTests
{
    private static TimeZoneInfo LosAngeles => TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [TestMethod]
    public void WireClockReadingIsInterpretedInTheSiteZoneWhateverOffsetTheSdkAttached()
    {
        // The SDK attaches the offset of the machine it runs on to an offset-less Mindbody time.
        var wire = new DateTimeOffset(2026, 12, 7, 7, 0, 0, TimeSpan.FromHours(5));
        var instant = SiteClock.ToInstant(wire, LosAngeles);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero), instant.ToUniversalTime());
        Assert.AreEqual("2026-12-07T07:00:00-08:00", SiteClock.Format(instant, LosAngeles));
    }

    [TestMethod]
    public void OffsetFollowsDaylightSavingOnTheInstantsOwnDate()
    {
        var summer = SiteClock.LocalToWire(new DateTime(2026, 7, 1, 9, 30, 0), LosAngeles);
        Assert.AreEqual("2026-07-01T09:30:00-07:00", SiteClock.Format(summer, LosAngeles));
        var winter = SiteClock.LocalToWire(new DateTime(2026, 12, 1, 9, 30, 0), LosAngeles);
        Assert.AreEqual("2026-12-01T09:30:00-08:00", SiteClock.Format(winter, LosAngeles));
    }
}

[TestClass]
public class MindbodyOptionsTests
{
    private static readonly MindbodyOptionsValidator Validator = new();

    private static MindbodyOptions Complete() => new()
    {
        ApiKey = "k", SiteId = "s", Username = "u", Password = "p",
    };

    [TestMethod]
    public void CompleteSettingsAreValid() => Assert.IsTrue(Validator.Validate(null, Complete()).Succeeded);

    [DataTestMethod]
    [DataRow("ApiKey")]
    [DataRow("SiteId")]
    [DataRow("Username")]
    [DataRow("Password")]
    public void AMissingOrBlankPartRefusesToStart(string part)
    {
        var o = Complete();
        typeof(MindbodyOptions).GetProperty(part)!.SetValue(o, "  ");
        var result = Validator.Validate(null, o);
        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, $"Mindbody:{part}");
    }

    [TestMethod]
    public void BaseUrlIsOptionalButMustBeAbsoluteWhenSet()
    {
        var o = Complete();
        o.BaseUrl = "not a url";
        Assert.IsTrue(Validator.Validate(null, o).Failed);
        o.BaseUrl = "https://mock.example.com/root";
        Assert.IsTrue(Validator.Validate(null, o).Succeeded);
    }
}

[TestClass]
public class MindbodyErrorsTests
{
    [TestMethod]
    public void ATimedOutWriteIsAnUnknownOutcome()
    {
        var ex = new SdkTimeoutException("timed out")
        {
            Method = HttpMethod.Post, RequestUri = new Uri("https://x.example/"), Timeout = TimeSpan.FromSeconds(10),
        };
        var studio = (StudioException)MindbodyErrors.Translate(ex, write: true, NullLogger.Instance);
        Assert.AreEqual(504, studio.Status);
        Assert.IsTrue(studio.OutcomeUnknown);
        var read = (StudioException)MindbodyErrors.Translate(ex, write: false, NullLogger.Instance);
        Assert.IsFalse(read.OutcomeUnknown);
    }

    [TestMethod]
    public void ConnectionFailureIsA502()
    {
        var ex = new SdkConnectionException("down") { Method = HttpMethod.Get, RequestUri = new Uri("https://x.example/") };
        Assert.AreEqual(502, ((StudioException)MindbodyErrors.Translate(ex, false, NullLogger.Instance)).Status);
    }

    [TestMethod]
    public void OurOwnCancellationIsNotWrapped()
    {
        var ex = new OperationCanceledException();
        Assert.AreSame(ex, MindbodyErrors.Translate(ex, true, NullLogger.Instance));
    }
}

[TestClass]
public class StaffTokenProviderTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public int Calls;
        public DateTimeOffset Expires;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref Calls);
            var json = $"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"token-{n}\",\"Expires\":\"{Expires:O}\"}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class StaticMonitor(MindbodyOptions value) : IOptionsMonitor<MindbodyOptions>
    {
        public MindbodyOptions CurrentValue => value;
        public MindbodyOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<MindbodyOptions, string?> listener) => null;
    }

    private static StaffTokenProvider Create(Stub stub, Clock clock)
    {
        var client = new MindbodyPublicApiClient(new HttpClient(stub), new MindbodyPublicApiClientOptions { ApiKey = "test-key" });
        var options = new StaticMonitor(new MindbodyOptions { ApiKey = "test-key", SiteId = "-99", Username = "u", Password = "p" });
        return new StaffTokenProvider(client, options, NullLogger<StaffTokenProvider>.Instance, clock);
    }

    [TestMethod]
    public async Task TokenIsCachedThenReplacedBeforeItExpiresSoTheAppKeepsWorkingForWeeks()
    {
        var clock = new Clock();
        var stub = new Stub { Expires = clock.Now.AddHours(24) };
        var provider = Create(stub, clock);

        Assert.AreEqual("token-1", await provider.GetAsync(default));
        Assert.AreEqual("token-1", await provider.GetAsync(default));
        Assert.AreEqual(1, stub.Calls);

        for (var day = 1; day <= 21; day++)
        {
            clock.Now = clock.Now.AddHours(24);
            stub.Expires = clock.Now.AddHours(24);
            StringAssert.StartsWith(await provider.GetAsync(default), "token-");
        }
        Assert.AreEqual(22, stub.Calls);
    }

    [TestMethod]
    public async Task ARejectedTokenIsDroppedAndReissued()
    {
        var clock = new Clock();
        var stub = new Stub { Expires = clock.Now.AddHours(24) };
        var provider = Create(stub, clock);
        var first = await provider.GetAsync(default);
        provider.Invalidate(first);
        Assert.AreEqual("token-2", await provider.GetAsync(default));
    }

    [TestMethod]
    public async Task ConcurrentCallersShareOneIssue()
    {
        var clock = new Clock();
        var stub = new Stub { Expires = clock.Now.AddHours(24) };
        var provider = Create(stub, clock);
        var tokens = await Task.WhenAll(provider.GetAsync(default), provider.GetAsync(default), provider.GetAsync(default), provider.GetAsync(default));
        foreach (var t in tokens) Assert.AreEqual("token-1", t);
        Assert.AreEqual(1, stub.Calls);
    }
}
