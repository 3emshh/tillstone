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
public class UIStellarStoreController(StoreRepository storeRepository, PaymentMethodHandlerDictionary handlers, StellarNetwork network, StellarDotnetSdk.Server server) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Settings(string storeId)
    {
        var store = HttpContext.GetStoreData();
        var blob = store.GetStoreBlob();
        var (xlm, usdc) = GetConfigs(store);
        var vm = new StellarSettingsViewModel
        {
            Address = xlm?.Address ?? usdc?.Address ?? "",
            XlmEnabled = xlm != null && !blob.IsExcluded(network.Xlm.PaymentMethodId),
            UsdcEnabled = usdc != null && !blob.IsExcluded(network.Usdc.PaymentMethodId),
            OtherUsdcAddress = OtherUsdcAddress(store)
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
        vm.OtherUsdcAddress = OtherUsdcAddress(store);
        var error = StellarAddress.Validate(vm.Address);
        if (error != null)
        {
            if (StellarAddress.LooksLikeSecretKey(vm.Address))
            {
                // Never put a secret key back into the page.
                ModelState.Remove(nameof(vm.Address));
                vm.Address = "";
            }
            ModelState.AddModelError(nameof(vm.Address), error);
            vm.AccountFound = null;
            return View("StellarSettings", vm);
        }

        // Stellar refuses USDC sent to an account without a trustline, so do not offer it to customers.
        // If Stellar cannot be reached, save anyway: the page then says the account was not checked.
        await CheckAccount(vm);
        if (vm.UsdcEnabled && (vm.AccountFound == false || vm.HasUsdcTrustline == false))
        {
            ModelState.AddModelError(nameof(vm.UsdcEnabled), "Not saved: this account cannot receive USDC yet. Add the USDC trustline first, or turn USDC off.");
            return View("StellarSettings", vm);
        }

        if (vm.OtherUsdcAddress != null && !vm.ReplaceBothAddresses)
        {
            ModelState.AddModelError(nameof(vm.ReplaceBothAddresses), "Not saved: XLM and USDC have different addresses now. Turn this on to use one address for both.");
            return View("StellarSettings", vm);
        }

        var blob = store.GetStoreBlob();
        foreach (var (asset, enabled) in new[] { (network.Xlm, vm.XlmEnabled), (network.Usdc, vm.UsdcEnabled) })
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

    private (StellarPaymentMethodConfig Xlm, StellarPaymentMethodConfig Usdc) GetConfigs(StoreData store) =>
        (store.GetPaymentMethodConfig<StellarPaymentMethodConfig>(network.Xlm.PaymentMethodId, handlers),
            store.GetPaymentMethodConfig<StellarPaymentMethodConfig>(network.Usdc.PaymentMethodId, handlers));

    // Null when USDC has no address or the same one as XLM. BTCPay's API can set them apart, this screen cannot.
    private string OtherUsdcAddress(StoreData store)
    {
        var (xlm, usdc) = GetConfigs(store);
        return xlm is null || usdc is null || xlm.Address == usdc.Address ? null : usdc.Address;
    }

    // Does the account exist on this Stellar network, and can it hold Circle USDC?
    private async Task CheckAccount(StellarSettingsViewModel vm)
    {
        if (!StellarDotnetSdk.StrKey.IsValidEd25519PublicKey(vm.Address))
            return;
        try
        {
            var account = await server.Accounts.Account(vm.Address);
            vm.AccountFound = true;
            vm.HasUsdcTrustline = account.Balances.Any(b =>
                b.AssetCode == network.Usdc.Code && b.AssetIssuer == network.Usdc.Issuer);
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
