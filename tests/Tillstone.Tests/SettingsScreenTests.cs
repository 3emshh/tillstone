using BTCPayServer;
using BTCPayServer.Data;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using StellarDotnetSdk.Accounts;
using Tillstone.Controllers;
using Tillstone.Payments;
using StoreData = BTCPayServer.Data.StoreData;

namespace Tillstone.Tests;

[Collection(nameof(OwnHorizonCollection))]
public class SettingsScreenTests
{
    private static readonly StellarNetwork Network = StellarNetwork.Testnet;

    private readonly FakeRefundHorizon horizon = new();
    private readonly StoreData store = new() { Id = "store" };
    private readonly UIStellarStoreController controller;

    public SettingsScreenTests()
    {
        store.SetStoreBlob(new StoreBlob());
        controller = new UIStellarStoreController(null!, new PaymentMethodHandlerDictionary(Network.Assets.Select(a => new StellarPaymentMethodHandler(a))),
            Network, new StellarDotnetSdk.Server(Network.HorizonUrl, new HttpClient(horizon)))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.SetStoreData(store);
    }

    // {0} is a secret key, {1} is that key in lower case, {2} has a space in it, {3} is only a part, {4} is a public address.
    [Theory]
    [InlineData("{0}")]
    [InlineData("{3}")]
    [InlineData("my key {0}")]
    [InlineData("key={0};")]
    [InlineData("{4} {0}")]
    [InlineData("my key {1}")]
    [InlineData("my key {2}")]
    public async Task ASecretKeyIsNeverPutBackIntoThePage(string format)
    {
        // A random key that is never used.
        var pair = KeyPair.Random();
        var key = pair.SecretSeed!;
        var input = string.Format(format, key, key.ToLowerInvariant(), key.Insert(28, " "), key[..50], pair.AccountId);
        controller.ModelState.SetModelValue(nameof(StellarSettingsViewModel.Address), input, input);

        var view = Assert.IsType<ViewResult>(await controller.Settings("store", new StellarSettingsViewModel { Address = input }));

        Assert.Equal("", Assert.IsType<StellarSettingsViewModel>(view.Model).Address);
        var address = controller.ModelState[nameof(StellarSettingsViewModel.Address)]!;
        Assert.Null(address.AttemptedValue);
        Assert.StartsWith("This looks like a secret key.", Assert.Single(address.Errors).ErrorMessage);
    }

    [Fact]
    public async Task AWrongAddressStaysInThePageSoItCanBeCorrected()
    {
        var input = KeyPair.Random().AccountId[..55];

        var view = Assert.IsType<ViewResult>(await controller.Settings("store", new StellarSettingsViewModel { Address = input }));

        Assert.Equal(input, Assert.IsType<StellarSettingsViewModel>(view.Model).Address);
        Assert.StartsWith("Enter a valid public Stellar address",
            Assert.Single(controller.ModelState[nameof(StellarSettingsViewModel.Address)]!.Errors).ErrorMessage);
    }
}
