using System.Security.Claims;
using BTCPayServer;
using BTCPayServer.Payments;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using StellarDotnetSdk.Accounts;
using Tillstone.Payments;
using StoreData = BTCPayServer.Data.StoreData;

namespace Tillstone.Tests;

// BTCPay's API saves an address without the settings screen, but it asks the payment method handler first.
public class AddressFromTheApiTests
{
    private readonly ListLogger<StellarPaymentMethodHandler> logger = new();
    private readonly string before = KeyPair.Random().AccountId;
    private readonly string after = KeyPair.Random().AccountId;

    private async Task<bool> Validate(string? previous, string address)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "merchant"), new Claim(ClaimTypes.Email, "merchant@example.com")], "test"));
        var context = new PaymentMethodConfigValidationContext(null!, new ModelStateDictionary(), new JObject { ["address"] = address }, user,
            previous is null ? null : new JObject { ["address"] = previous }, new StoreData { Id = "store" });
        await new StellarPaymentMethodHandler(StellarNetwork.Testnet.Usdc, logger).ValidatePaymentMethodConfig(context);
        Assert.Equal(address.Trim(), context.Config["address"]!.Value<string>());
        return context.ModelState.IsValid;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LogsWhoAskedForAnotherAddress(bool hadAddress)
    {
        Assert.True(await Validate(hadAddress ? before : null, $" {after} "));

        Assert.Equal($"Tillstone: user merchant asked through BTCPay's API to change the USDC address of store store from {(hadAddress ? before : "none")} to {after}",
            Assert.Single(logger.Of(LogLevel.Warning)));
    }

    [Fact]
    public async Task LogsNothingWhenTheAddressStaysTheSameOrIsRefused()
    {
        Assert.True(await Validate(before, before));
        Assert.False(await Validate(before, "SNOTAREALSECRETKEY"));

        Assert.Empty(logger.Of(LogLevel.Warning));
    }
}
