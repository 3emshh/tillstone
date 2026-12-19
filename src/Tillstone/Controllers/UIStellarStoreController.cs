using System;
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
        var pmi = StellarAsset.Xlm.PaymentMethodId;
        var config = store.GetPaymentMethodConfig<StellarPaymentMethodConfig>(pmi, handlers);
        var vm = new StellarSettingsViewModel
        {
            Address = config?.Address ?? "",
            Enabled = config != null && !store.GetStoreBlob().IsExcluded(pmi)
        };
        (vm.AccountFound, vm.AccountCheckFailed) = await AccountExists(vm.Address);
        return View("StellarSettings", vm);
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Settings(string storeId, StellarSettingsViewModel vm)
    {
        var store = HttpContext.GetStoreData();
        var pmi = StellarAsset.Xlm.PaymentMethodId;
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

        store.SetPaymentMethodConfig(handlers[pmi], new StellarPaymentMethodConfig { Address = vm.Address });
        var blob = store.GetStoreBlob();
        blob.SetExcluded(pmi, !vm.Enabled);
        store.SetStoreBlob(blob);
        await storeRepository.UpdateStore(store);

        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = "Stellar settings saved."
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    // Testnet only for now. Returns (found, checkFailed): found is null when not checked.
    private static async Task<(bool? Found, bool CheckFailed)> AccountExists(string address)
    {
        if (!StellarDotnetSdk.StrKey.IsValidEd25519PublicKey(address))
            return (null, false);
        try
        {
            var server = new StellarDotnetSdk.Server(StellarListener.HorizonUrl);
            await server.Accounts.Account(address);
            return (true, false);
        }
        catch (StellarDotnetSdk.Requests.HttpResponseException e) when (e.StatusCode == 404)
        {
            return (false, false);
        }
        catch (Exception)
        {
            return (null, true);
        }
    }
}
