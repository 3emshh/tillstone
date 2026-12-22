using System.Reflection;
using BTCPayServer;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using StellarDotnetSdk.Accounts;
using Tillstone.Controllers;
using Tillstone.Payments;
using StoreData = BTCPayServer.Data.StoreData;

namespace Tillstone.Tests;

[Collection(nameof(OwnHorizonCollection))]
public class SettingsScreenTests(ListenerDatabase database) : IAsyncLifetime
{
    private static readonly StellarNetwork Network = StellarNetwork.Testnet;

    private readonly FakeRefundHorizon horizon = new();
    private readonly StoreData store = new() { Id = "store" };
    private readonly PaymentMethodHandlerDictionary handlers = new(Network.Assets.Select(a => new StellarPaymentMethodHandler(a)));
    private UIStellarStoreController controller = null!;

    // Only the tests that save need the database.
    public async ValueTask InitializeAsync()
    {
        store.SetStoreBlob(new StoreBlob());
        StoreRepository? stores = null;
        if (ListenerDatabase.IsAvailable)
        {
            await using var context = database.Tester.CreateContext();
            await context.Stores.Where(s => s.Id == store.Id).ExecuteDeleteAsync(TestContext.Current.CancellationToken);
            context.Stores.Add(store);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
            stores = new StoreRepository(database.Tester.CreateContextFactory(), new JsonSerializerSettings(), database.Tester.CreateEventAggregator(), null!);
        }
        controller = new UIStellarStoreController(stores!, handlers,
            Network, new StellarDotnetSdk.Server(Network.HorizonUrl, new HttpClient(horizon)))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            TempData = new TempDataDictionary(new DefaultHttpContext(), new NoTempData())
        };
        controller.HttpContext.SetStoreData(store);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();

        public void SaveTempData(HttpContext context, IDictionary<string, object> values)
        {
        }
    }

    private string CreateAccount()
    {
        var address = KeyPair.Random().AccountId;
        horizon.AddAccount(address, "100", "0");
        return address;
    }

    private void SetAddress(StellarAsset asset, string address) =>
        store.SetPaymentMethodConfig(handlers[asset.PaymentMethodId], new StellarPaymentMethodConfig { Address = address });

    // The addresses in the database, first XLM and then USDC.
    private async Task<string?[]> SavedAddresses()
    {
        await using var context = database.Tester.CreateContext();
        var saved = await context.Stores.SingleAsync(s => s.Id == store.Id, TestContext.Current.CancellationToken);
        return Network.Assets.Select(a => saved.GetPaymentMethodConfig<StellarPaymentMethodConfig>(a.PaymentMethodId, handlers)?.Address).ToArray();
    }

    private static StellarSettingsViewModel ModelOf(IActionResult result) =>
        Assert.IsType<StellarSettingsViewModel>(Assert.IsType<ViewResult>(result).Model);

    [Fact]
    public void NeedsALoginThatMayModifyTheStoreAndAnAntiforgeryToken()
    {
        var type = typeof(UIStellarStoreController);
        var authorize = type.GetCustomAttributes<AuthorizeAttribute>().ToList();
        Assert.All(authorize, a => Assert.Equal(AuthenticationSchemes.Cookie, a.AuthenticationSchemes));
        Assert.Contains(authorize, a => a.Policy == Policies.CanModifyStoreSettings);
        Assert.StartsWith("stores/{storeId}/", type.GetCustomAttribute<RouteAttribute>()!.Template);
        Assert.Empty(type.GetCustomAttributes<AllowAnonymousAttribute>());

        var actions = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(2, actions.Length);
        Assert.All(actions, a => Assert.Empty(a.GetCustomAttributes<AllowAnonymousAttribute>()));
        Assert.All(actions.Where(a => a.GetCustomAttribute<HttpGetAttribute>() is null),
            a => Assert.NotNull(a.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>()));
    }

    // BTCPay's API can give XLM and USDC an address of their own.
    [Fact]
    public async Task ShowsBothAddressesWhenTheyDiffer()
    {
        var (xlm, usdc) = (CreateAccount(), CreateAccount());
        SetAddress(Network.Xlm, xlm);
        SetAddress(Network.Usdc, usdc);

        var vm = ModelOf(await controller.Settings("store"));

        Assert.Equal((xlm, usdc), (vm.Address, vm.OtherUsdcAddress));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ShowsOneAddressWhenThereIsNoOther(bool hasXlm, bool hasUsdc)
    {
        var address = CreateAccount();
        if (hasXlm)
            SetAddress(Network.Xlm, address);
        if (hasUsdc)
            SetAddress(Network.Usdc, address);

        var vm = ModelOf(await controller.Settings("store"));

        Assert.Equal((hasXlm || hasUsdc ? address : "", null), (vm.Address, vm.OtherUsdcAddress));
    }

    [Fact]
    public async Task ReplacesTwoDifferentAddressesOnlyAfterAConfirmation()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var (xlm, usdc) = (CreateAccount(), CreateAccount());
        SetAddress(Network.Xlm, xlm);
        SetAddress(Network.Usdc, usdc);
        await using (var context = database.Tester.CreateContext())
        {
            context.Stores.Update(store);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var vm = ModelOf(await controller.Settings("store", new StellarSettingsViewModel { Address = xlm, XlmEnabled = true, UsdcEnabled = true }));

        Assert.Equal([xlm, usdc], await SavedAddresses());
        Assert.Equal(usdc, vm.OtherUsdcAddress);
        Assert.StartsWith("Not saved:", Assert.Single(controller.ModelState[nameof(vm.ReplaceBothAddresses)]!.Errors).ErrorMessage);

        controller.ModelState.Clear();
        Assert.IsType<RedirectToActionResult>(await controller.Settings("store",
            new StellarSettingsViewModel { Address = xlm, XlmEnabled = true, UsdcEnabled = true, ReplaceBothAddresses = true }));

        Assert.Equal([xlm, xlm], await SavedAddresses());
    }

    [Fact]
    public async Task ChangesOneSharedAddressWithoutAConfirmation()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var (before, after) = (CreateAccount(), CreateAccount());
        SetAddress(Network.Xlm, before);
        SetAddress(Network.Usdc, before);

        Assert.IsType<RedirectToActionResult>(await controller.Settings("store", new StellarSettingsViewModel { Address = after, XlmEnabled = true, UsdcEnabled = true }));

        Assert.Equal([after, after], await SavedAddresses());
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
