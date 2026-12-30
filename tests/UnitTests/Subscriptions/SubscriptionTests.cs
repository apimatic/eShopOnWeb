using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

public class MaxioSettingsValidatorTests
{
    private static MaxioSettings Valid() => new() { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };

    [Fact]
    public void Accepts_complete_settings() =>
        Assert.True(new MaxioSettingsValidator().Validate(null, Valid()).Succeeded);

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Rejects_blank_required_values(string? blank)
    {
        foreach (var s in new[]
        {
            new MaxioSettings { ApiKey = blank, Subdomain = "s", ProductFamilyHandle = "f" },
            new MaxioSettings { ApiKey = "k", Subdomain = blank, ProductFamilyHandle = "f" },
            new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = blank },
        })
            Assert.False(new MaxioSettingsValidator().Validate(null, s).Succeeded);
    }

    [Fact]
    public void Rejects_relative_base_url()
    {
        var s = Valid();
        s.BaseUrl = "not-a-url";
        Assert.False(new MaxioSettingsValidator().Validate(null, s).Succeeded);
        s.BaseUrl = "http://localhost:1234";
        Assert.True(new MaxioSettingsValidator().Validate(null, s).Succeeded);
    }
}

public class ConvergeTests
{
    [Fact]
    public async Task Existing_record_is_the_success_without_a_write()
    {
        var writes = 0;
        var result = await new Converge().Once<string>("k",
            _ => Task.FromResult<string?>("found"),
            _ => { writes++; return Task.FromResult("new"); }, CancellationToken.None);
        Assert.Equal("found", result);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task Concurrent_callers_of_one_key_write_once()
    {
        string? record = null;
        var writes = 0;
        var converge = new Converge();
        Task<string> Call() => converge.Once<string>("k",
            _ => Task.FromResult(record),
            async _ => { await Task.Delay(50); writes++; return record = "created"; }, CancellationToken.None);
        var all = await Task.WhenAll(Call(), Call(), Call());
        Assert.All(all, r => Assert.Equal("created", r));
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task Dropped_write_that_landed_is_answered_with_the_record()
    {
        string? record = null;
        var result = await new Converge().Once<string>("k",
            _ => Task.FromResult(record),
            _ =>
            {
                record = "landed";
                throw new SdkConnectionException("dropped")
                {
                    Method = System.Net.Http.HttpMethod.Post,
                    RequestUri = new Uri("https://x.example/"),
                };
            }, CancellationToken.None);
        Assert.Equal("landed", result);
    }

    [Fact]
    public async Task Real_refusal_stands_when_nothing_holds_the_key()
    {
        await Assert.ThrowsAsync<SdkConnectionException>(() => new Converge().Once<string>("k",
            _ => Task.FromResult<string?>(null),
            _ => throw new SdkConnectionException("dropped")
            {
                Method = System.Net.Http.HttpMethod.Post,
                RequestUri = new Uri("https://x.example/"),
            }, CancellationToken.None));
    }
}
