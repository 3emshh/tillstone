using System.Reflection;
using System.Security.Claims;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using StellarDotnetSdk.Accounts;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;
using StoreData = BTCPayServer.Data.StoreData;

namespace Tillstone.Tests;

[Collection(nameof(OwnHorizonCollection))]
public class SettingsScreenTests(ListenerDatabase database) : IAsyncLifetime
{
    private static readonly StellarNetwork Network = StellarNetwork.Testnet;

    private readonly FakeRefundHorizon horizon = new();
    private readonly List<string> requests = [];
    private readonly ListLogger<UIStellarStoreController> logger = new();
    private readonly StoreData store = new() { Id = "store" };
    private readonly PaymentMethodHandlerDictionary handlers = new(Network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance)));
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
            Network, new HorizonClient(new HttpClient(new ChangedAnswers(horizon, (path, _) => requests.Add(path))), Network.HorizonUrl),
            WalletRateLimitTests.CreateRateLimits(), NullStringLocalizer.Instance, logger)
        {
            TempData = new TempDataDictionary(new DefaultHttpContext(), new NoTempData())
        };
        LogInAs("merchant");
    }

    // A new request of this user.
    private void LogInAs(string user)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user)], "test")) }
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

    // The addresses in the database: XLM, USDC, EURC.
    private async Task<string?[]> SavedAddresses()
    {
        await using var context = database.Tester.CreateContext();
        var saved = await context.Stores.SingleAsync(s => s.Id == store.Id, TestContext.Current.CancellationToken);
        return Network.Assets.Select(a => saved.GetPaymentMethodConfig<StellarPaymentMethodConfig>(a.PaymentMethodId, handlers)?.Address).ToArray();
    }

    // The form with a switch for each asset, as the page posts it.
    private static StellarSettingsViewModel Form(string address, bool xlm, bool usdc, bool eurc, bool replace = false) => new()
    {
        Address = address,
        Assets =
        [
            new StellarAssetSettings { Code = "XLM", Enabled = xlm },
            new StellarAssetSettings { Code = "USDC", Enabled = usdc },
            new StellarAssetSettings { Code = "EURC", Enabled = eurc }
        ],
        ReplaceAllAddresses = replace
    };

    private static IEnumerable<string> Enabled(StellarSettingsViewModel vm) => vm.Assets.Where(a => a.Enabled).Select(a => a.Code);

    // The errors of the switches, by asset.
    private IEnumerable<string> RefusedAssets() => Network.Assets
        .Where((_, i) => controller.ModelState.TryGetValue($"Assets[{i}].Enabled", out var entry) && entry.Errors.Count > 0)
        .Select(a => a.Code);

    private async Task SaveStoreDirectly()
    {
        await using var context = database.Tester.CreateContext();
        context.Stores.Update(store);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    // The payment methods BTCPay offers on a new invoice.
    private async Task<IEnumerable<string>> OfferedMethods()
    {
        await using var context = database.Tester.CreateContext();
        var saved = await context.Stores.SingleAsync(s => s.Id == store.Id, TestContext.Current.CancellationToken);
        return saved.GetPaymentMethodConfigs(true).Keys.Select(k => k.ToString()).Order();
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

    // BTCPay's API can give each asset an address of its own.
    [Fact]
    public async Task ShowsBothAddressesWhenTheyDiffer()
    {
        var (xlm, usdc) = (CreateAccount(), CreateAccount());
        SetAddress(Network.Xlm, xlm);
        SetAddress(Network.Usdc, usdc);

        var vm = ModelOf(await controller.Settings());

        Assert.True(vm.AddressesDiffer);
        Assert.Equal(xlm, vm.Address);
        Assert.Equal([xlm, usdc, null], vm.Assets.Select(a => a.SavedAddress));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ShowsThatOnlyEurcHasAnotherAddress(bool hasXlm, bool hasUsdc)
    {
        var (shared, eurc) = (CreateAccount(), CreateAccount());
        if (hasXlm)
            SetAddress(Network.Xlm, shared);
        if (hasUsdc)
            SetAddress(Network.Usdc, shared);
        SetAddress(Network.Eurc, eurc);

        var vm = ModelOf(await controller.Settings());

        Assert.True(vm.AddressesDiffer);
        Assert.Equal(shared, vm.Address);
        Assert.Equal([hasXlm ? shared : null, hasUsdc ? shared : null, eurc], vm.Assets.Select(a => a.SavedAddress));
    }

    [Fact]
    public async Task AStoreFromBeforeEurcKeepsItOff()
    {
        var address = CreateAccount();
        SetAddress(Network.Xlm, address);
        SetAddress(Network.Usdc, address);

        var vm = ModelOf(await controller.Settings());

        Assert.Equal(["XLM", "USDC"], Enabled(vm));
    }

    // {posted}: the form has a switch for EURC. A page that was opened before the update has none.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavingAStoreFromBeforeEurcKeepsItOff(bool posted)
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var address = CreateAccount();
        SetAddress(Network.Xlm, address);
        SetAddress(Network.Usdc, address);
        await SaveStoreDirectly();
        var form = Form(address, xlm: true, usdc: true, eurc: false);
        if (!posted)
            form.Assets.RemoveAt(2);

        Assert.IsType<RedirectToActionResult>(await controller.Settings("store", form));

        Assert.Equal(["USDC-STELLAR", "XLM-STELLAR"], await OfferedMethods());
        Assert.Equal(["XLM", "USDC"], Enabled(ModelOf(await controller.Settings())));
    }

    [Fact]
    public async Task APageWithoutSwitchesChangesNoSwitch()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var address = CreateAccount();
        SetAddress(Network.Xlm, address);
        SetAddress(Network.Usdc, address);
        await SaveStoreDirectly();

        Assert.IsType<RedirectToActionResult>(await controller.Settings("store", new StellarSettingsViewModel { Address = address }));

        Assert.Equal(["USDC-STELLAR", "XLM-STELLAR"], await OfferedMethods());
    }

    [Theory]
    [InlineData(true, true, "")]
    [InlineData(true, false, "EURC")]
    [InlineData(false, true, "USDC")]
    [InlineData(false, false, "USDC,EURC")]
    public async Task EachAssetNeedsItsOwnTrustline(bool hasUsdc, bool hasEurc, string refused)
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var address = KeyPair.Random().AccountId;
        horizon.AddAccount(address, "100", hasUsdc ? "0" : null, eurc: hasEurc ? "0" : null);

        var result = await controller.Settings("store", Form(address, xlm: true, usdc: true, eurc: true));

        Assert.Equal(refused, string.Join(",", RefusedAssets()));
        if (refused.Length == 0)
        {
            Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(["EURC-STELLAR", "USDC-STELLAR", "XLM-STELLAR"], await OfferedMethods());
            return;
        }
        Assert.Equal([null, hasUsdc, hasEurc], ModelOf(result).Assets.Select(a => a.HasTrustline));
        Assert.All(await SavedAddresses(), Assert.Null);
    }

    [Fact]
    public async Task AnAssetThatIsOffNeedsNoTrustline()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var address = KeyPair.Random().AccountId;
        horizon.AddAccount(address, "100", null, eurc: "0");

        Assert.IsType<RedirectToActionResult>(await controller.Settings("store", Form(address, xlm: false, usdc: false, eurc: true)));

        Assert.Equal(["EURC-STELLAR"], await OfferedMethods());
    }

    [Fact]
    public async Task ATrustlineForEurcFromAnotherIssuerDoesNotCount()
    {
        var address = KeyPair.Random().AccountId;
        horizon.AddAccount(address, "100", null, eurc: "0", eurcIssuer: KeyPair.Random().AccountId);

        var vm = ModelOf(await controller.Settings("store", Form(address, xlm: true, usdc: false, eurc: true)));

        Assert.Equal(["EURC"], RefusedAssets());
        Assert.False(vm.Assets[2].HasTrustline);
    }

    [Fact]
    public async Task AnAccountThatDoesNotExistCanOnlyHaveXlmOn()
    {
        ModelOf(await controller.Settings("store", Form(KeyPair.Random().AccountId, xlm: true, usdc: true, eurc: true)));

        Assert.Equal(["USDC", "EURC"], RefusedAssets());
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

        var vm = ModelOf(await controller.Settings());

        Assert.Equal((hasXlm || hasUsdc ? address : "", false), (vm.Address, vm.AddressesDiffer));
    }

    [Fact]
    public async Task ReplacesTwoDifferentAddressesOnlyAfterAConfirmation()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var (xlm, usdc) = (CreateAccount(), CreateAccount());
        SetAddress(Network.Xlm, xlm);
        SetAddress(Network.Usdc, usdc);
        await SaveStoreDirectly();

        var vm = ModelOf(await controller.Settings("store", Form(xlm, xlm: true, usdc: true, eurc: false)));

        Assert.Equal([xlm, usdc, null], await SavedAddresses());
        Assert.Equal(usdc, vm.Assets[1].SavedAddress);
        Assert.StartsWith("Not saved:", Assert.Single(controller.ModelState[nameof(vm.ReplaceAllAddresses)]!.Errors).ErrorMessage);

        controller.ModelState.Clear();
        Assert.IsType<RedirectToActionResult>(await controller.Settings("store",
            Form(xlm, xlm: true, usdc: true, eurc: false, replace: true)));

        Assert.Equal([xlm, xlm, xlm], await SavedAddresses());
    }

    [Fact]
    public async Task ChangesOneSharedAddressWithoutAConfirmation()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var (before, after) = (CreateAccount(), CreateAccount());
        SetAddress(Network.Xlm, before);
        SetAddress(Network.Usdc, before);

        Assert.IsType<RedirectToActionResult>(await controller.Settings("store", Form(after, xlm: true, usdc: true, eurc: false)));

        Assert.Equal([after, after, after], await SavedAddresses());
    }

    private async Task UseUpTheLimit()
    {
        for (var i = 0; i < 10; i++)
            Assert.False(ModelOf(await controller.Settings()).AccountCheckSkipped);
        Assert.Equal(10, requests.Count);
    }

    [Fact]
    public async Task AboveTheLimitThePageOpensWithoutAskingHorizon()
    {
        var address = CreateAccount();
        SetAddress(Network.Xlm, address);
        await UseUpTheLimit();

        var vm = ModelOf(await controller.Settings());

        Assert.Equal((address, true, null, false), (vm.Address, vm.AccountCheckSkipped, vm.AccountFound, vm.AccountCheckFailed));
        Assert.Equal(["XLM"], Enabled(vm));
        Assert.Equal((200, 10), (controller.Response.StatusCode, requests.Count));
        Assert.Contains("This account was not checked: too many requests to Stellar in a short time.",
            await ViewRenderer.Render("StellarSettings", vm, NullStringLocalizer.Instance));

        LogInAs("someone else");
        Assert.True(ModelOf(await controller.Settings()).AccountFound);
    }

    // Otherwise someone could use up the limit first, and then turn on an asset without a trustline.
    [Fact]
    public async Task AboveTheLimitNothingIsSaved()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var (before, after) = (CreateAccount(), KeyPair.Random().AccountId);
        horizon.AddAccount(after, "100", null);
        SetAddress(Network.Xlm, before);
        await SaveStoreDirectly();
        await UseUpTheLimit();

        var vm = ModelOf(await controller.Settings("store", Form(after, xlm: false, usdc: true, eurc: true)));

        Assert.Equal((429, "Too many requests to Stellar in a short time. Wait a minute and try again."), (controller.Response.StatusCode, vm.Error));
        Assert.Equal(after, vm.Address);
        Assert.Equal(["USDC", "EURC"], Enabled(vm));
        Assert.Contains(vm.Error, await ViewRenderer.Render("StellarSettings", vm, NullStringLocalizer.Instance));
        Assert.Equal(10, requests.Count);
        Assert.Equal([before, null, null], await SavedAddresses());
        Assert.Equal(["XLM-STELLAR"], await OfferedMethods());
    }

    // A store without an address asks Horizon nothing.
    [Fact]
    public async Task APageWithoutAnAddressDoesNotCountForTheLimit()
    {
        for (var i = 0; i < 20; i++)
            Assert.False(ModelOf(await controller.Settings()).AccountCheckSkipped);
        Assert.Empty(requests);
    }

    [Fact]
    public async Task LogsWhoChangedWhichAddress()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var (before, after) = (CreateAccount(), CreateAccount());
        SetAddress(Network.Xlm, before);
        SetAddress(Network.Usdc, after);
        await SaveStoreDirectly();
        string[] expected =
        [
            $"Tillstone: user merchant changed the XLM address of store store from {before} to {after}",
            $"Tillstone: user merchant changed the EURC address of store store from none to {after}"
        ];

        // Refused, because the addresses differ.
        ModelOf(await controller.Settings("store", Form(after, xlm: true, usdc: true, eurc: false)));
        Assert.Empty(logger.Of(LogLevel.Warning));

        controller.ModelState.Clear();
        Assert.IsType<RedirectToActionResult>(await controller.Settings("store", Form(after, xlm: true, usdc: true, eurc: false, replace: true)));
        Assert.Equal(expected, logger.Of(LogLevel.Warning));

        // Only a switch.
        Assert.IsType<RedirectToActionResult>(await controller.Settings("store", Form(after, xlm: true, usdc: false, eurc: false)));
        Assert.Equal(expected, logger.Of(LogLevel.Warning));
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
