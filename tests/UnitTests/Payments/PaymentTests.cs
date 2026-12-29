using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Payments;

public class PayPalOptionsTests
{
    private static PayPalOptions Valid() => new() { ClientId = "id", ClientSecret = "secret", Environment = "sandbox", Currency = "USD" };

    [Fact]
    public void Valid_settings_pass() => Valid().Validate();

    [Theory]
    [InlineData("ClientId")]
    [InlineData("ClientSecret")]
    [InlineData("Environment")]
    [InlineData("Currency")]
    public void Missing_or_blank_part_refuses_to_start_and_names_the_key(string key)
    {
        var o = Valid();
        typeof(PayPalOptions).GetProperty(key)!.SetValue(o, "  ");
        var ex = Assert.Throws<InvalidOperationException>(o.Validate);
        Assert.Contains("PayPal:" + key, ex.Message);
    }

    [Fact]
    public void Unsupported_environment_and_bad_base_url_are_rejected()
    {
        var o = Valid(); o.Environment = "live";
        Assert.Throws<InvalidOperationException>(o.Validate);
        o = Valid(); o.BaseUrl = "not a url";
        Assert.Throws<InvalidOperationException>(o.Validate);
    }
}

public class KeyedLockTests
{
    [Fact]
    public async Task Callers_of_one_key_take_turns()
    {
        var locks = new KeyedLock();
        var inside = 0; var max = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using (await locks.AcquireAsync("k"))
            {
                max = Math.Max(max, ++inside);
                await Task.Delay(5);
                inside--;
            }
        }));
        Assert.Equal(1, max);
    }

    [Fact]
    public async Task Entries_are_removed_when_the_last_user_leaves()
    {
        var locks = new KeyedLock();
        for (var i = 0; i < 100; i++) (await locks.AcquireAsync("key" + i)).Dispose();
        var field = typeof(KeyedLock).GetField("_entries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        Assert.Empty((System.Collections.ICollection)field.GetValue(locks)!);
    }
}

public class CardValidationTests
{
    [Fact]
    public void Card_details_never_appear_in_exception_messages()
    {
        var card = new CardInput("41111111111111", "bad", "123", "n", null);
        var ex = Assert.Throws<PaymentException>(() => SavedCardService.ValidateCard(card, true));
        Assert.DoesNotContain("4111", ex.Message);
        Assert.Equal(400, ex.StatusCode);
    }

    [Fact]
    public void Amounts_are_formatted_to_the_cent_with_invariant_culture() =>
        Assert.Equal("19.50", PayPalGateway.FormatAmount(19.5m));
}
