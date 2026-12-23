using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

/// <summary>
/// Options monitor that validates on every read, like the real one does for a value that is not cached yet.
/// </summary>
public sealed class TestOptionsMonitor : IOptionsMonitor<MaxioOptions>
{
    private readonly MaxioOptions _options;

    public TestOptionsMonitor(MaxioOptions options)
    {
        _options = options;
    }

    public static MaxioOptions ValidOptions() => new()
    {
        ApiKey = "test-api-key",
        Subdomain = "acme",
        ProductFamilyHandle = "plans",
        MaxRetries = 0,
        PlanCacheSeconds = 0
    };

    public MaxioOptions CurrentValue
    {
        get
        {
            var result = new MaxioOptionsValidator().Validate(null, _options);
            if (result.Failed)
            {
                throw new OptionsValidationException(Options.DefaultName, typeof(MaxioOptions), result.Failures);
            }

            return _options;
        }
    }

    public MaxioOptions Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<MaxioOptions, string?> listener) => null;
}
