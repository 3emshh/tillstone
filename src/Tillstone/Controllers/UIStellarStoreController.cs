using System;
using System.Linq;
using System.Threading.Tasks;
using BTCPayServer;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Controllers;

[Area(Plugin.Area)]
[Route("stores/{storeId}/tillstone/stellar")]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class UIStellarStoreController(StoreRepository storeRepository, PaymentMethodHandlerDictionary handlers) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Settings(string storeId)
    {
        var store = HttpContext.GetStoreData();
        var blob = store.GetStoreBlob();
        var xlm = store.GetPaymentMethodConfig<StellarPaymentMethodConfig>(StellarAsset.Xlm.PaymentMethodId, handlers);
        var usdc = store.GetPaymentMethodConfig<StellarPaymentMethodConfig>(StellarAsset.Usdc.PaymentMethodId, handlers);
        var vm = new StellarSettingsViewModel
        {
            Address = xlm?.Address ?? usdc?.Address ?? "",
            XlmEnabled = xlm != null && !blob.IsExcluded(StellarAsset.Xlm.PaymentMethodId),
            UsdcEnabled = usdc != null && !blob.IsExcluded(StellarAsset.Usdc.PaymentMethodId)
        };
        await CheckAccount(vm);
        return View("StellarSettings", vm);
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Settings(string storeId, StellarSettingsViewModel vm)
    {
        var store = HttpContext.GetStoreData();
        vm.Address = (vm.Address ?? "").Trim();
        var error = StellarAddress.Validate(vm.Address);
        if (error != null)
        {
            if (vm.Address.StartsWith("S", StringComparison.Ordinal))
            {
                // Never echo something that looks like a secret key back into the page.
                ModelState.Remove(nameof(vm.Address));
                vm.Address = "";
            }
            ModelState.AddModelError(nameof(vm.Address), error);
            vm.AccountFound = null;
            return View("StellarSettings", vm);
        }

        var blob = store.GetStoreBlob();
        foreach (var (asset, enabled) in new[] { (StellarAsset.Xlm, vm.XlmEnabled), (StellarAsset.Usdc, vm.UsdcEnabled) })
        {
            store.SetPaymentMethodConfig(handlers[asset.PaymentMethodId], new StellarPaymentMethodConfig { Address = vm.Address });
            blob.SetExcluded(asset.PaymentMethodId, !enabled);
        }
        store.SetStoreBlob(blob);
        await storeRepository.UpdateStore(store);

        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = "Stellar settings saved."
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    // Testnet only for now: does the account exist, and can it hold Circle USDC?
    private static async Task CheckAccount(StellarSettingsViewModel vm)
    {
        if (!StellarDotnetSdk.StrKey.IsValidEd25519PublicKey(vm.Address))
            return;
        try
        {
            var server = new StellarDotnetSdk.Server(StellarListener.HorizonUrl);
            var account = await server.Accounts.Account(vm.Address);
            vm.AccountFound = true;
            vm.HasUsdcTrustline = account.Balances.Any(b =>
                b.AssetCode == StellarAsset.Usdc.Code && b.AssetIssuer == StellarAsset.Usdc.Issuer);
        }
        catch (StellarDotnetSdk.Requests.HttpResponseException e) when (e.StatusCode == 404)
        {
            vm.AccountFound = false;
        }
        catch (Exception)
        {
            vm.AccountCheckFailed = true;
        }
    }
}
