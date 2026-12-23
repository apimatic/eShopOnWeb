using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.TestSupport.Maxio;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

/// <summary>
/// Wires the real Maxio client and service to a <see cref="FakeMaxioApi"/>. Each instance stands for one
/// application instance (it has its own in-process lock and cache); several can share one fake site.
/// </summary>
internal sealed class MaxioTestHost
{
    public MaxioTestHost(FakeMaxioApi? api = null, MaxioOptions? options = null)
    {
        Api = api ?? new FakeMaxioApi();
        Options = options ?? new MaxioOptions
        {
            ApiKey = FakeMaxioApi.ApiKey,
            BaseUrl = FakeMaxioApi.BaseUrl,
            ProductFamilyHandle = FakeMaxioApi.FamilyHandle
        };

        var monitor = new StaticOptionsMonitor(Options);
        Client = new MaxioClient(new HttpClient(Api, disposeHandler: false), monitor, NullLogger<MaxioClient>.Instance);
        Service = new MaxioSubscriptionService(
            Client,
            monitor,
            new KeyedAsyncLock(),
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<MaxioSubscriptionService>.Instance);
    }

    public FakeMaxioApi Api { get; }

    public MaxioOptions Options { get; }

    public MaxioClient Client { get; }

    public MaxioSubscriptionService Service { get; }

    private sealed class StaticOptionsMonitor : IOptionsMonitor<MaxioOptions>
    {
        public StaticOptionsMonitor(MaxioOptions value) => CurrentValue = value;

        public MaxioOptions CurrentValue { get; }

        public MaxioOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<MaxioOptions, string?> listener) => null;
    }
}
