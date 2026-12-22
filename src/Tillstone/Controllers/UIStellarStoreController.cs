using System;
using System.Collections.Generic;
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
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Controllers;

[Area(Plugin.Area)]
[Route("stores/{storeId}/tillstone/stellar")]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class UIStellarStoreController(StoreRepository storeRepository, PaymentMethodHandlerDictionary handlers, StellarNetwork network, HorizonClient horizon,
    NicolasDorier.RateLimits.IRateLimitService rateLimits, IStringLocalizer localizer, ILogger<UIStellarStoreController> logger) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Settings()
    {
        var store = HttpContext.GetStoreData();
        var assets = LoadAssets(store, []);
        var vm = new StellarSettingsViewModel
        {
            Address = assets.Select(a => a.SavedAddress).FirstOrDefault(a => a != null) ?? "",
            Assets = assets
        };
        if (StellarDotnetSdk.StrKey.IsValidEd25519PublicKey(vm.Address))
        {
            vm.AccountCheckSkipped = await IsRateLimited();
            if (!vm.AccountCheckSkipped)
                await CheckAccount(vm);
        }
        return View("StellarSettings", vm);
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Settings(string storeId, StellarSettingsViewModel vm)
    {
        var store = HttpContext.GetStoreData();
        vm.Address = (vm.Address ?? "").Trim();
        vm.Assets = LoadAssets(store, vm.Assets);
        var error = StellarAddress.Validate(vm.Address, localizer);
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

        // Without the check below someone could turn on an asset that the account cannot receive, so nothing is saved.
        if (await IsRateLimited())
        {
            vm.Error = localizer["Too many requests to Stellar in a short time. Wait a minute and try again."];
            Response.StatusCode = 429;
            return View("StellarSettings", vm);
        }

        // Stellar refuses an asset like USDC when the account has no trustline for it, so do not offer it to customers.
        // If Stellar cannot be reached, save anyway: the page then says the account was not checked.
        await CheckAccount(vm);
        for (var i = 0; i < vm.Assets.Count; i++)
        {
            var (asset, code) = (vm.Assets[i], vm.Assets[i].Code);
            if (asset.Enabled && asset.Asset.Issuer.Length > 0 && (vm.AccountFound == false || asset.HasTrustline == false))
                ModelState.AddModelError($"{nameof(vm.Assets)}[{i}].{nameof(asset.Enabled)}", localizer["Not saved: this account cannot receive {0} yet. Add the {0} trustline first, or turn {0} off.", code]);
        }
        if (vm.AddressesDiffer && !vm.ReplaceAllAddresses)
            ModelState.AddModelError(nameof(vm.ReplaceAllAddresses), localizer["Not saved: your assets have different addresses now. Turn this on to use one address for all of them."]);
        if (!ModelState.IsValid)
            return View("StellarSettings", vm);

        var blob = store.GetStoreBlob();
        foreach (var asset in vm.Assets)
        {
            var id = asset.Asset.PaymentMethodId;
            store.SetPaymentMethodConfig(handlers[id], new StellarPaymentMethodConfig { Address = vm.Address });
            blob.SetExcluded(id, !asset.Enabled);
        }
        store.SetStoreBlob(blob);
        await storeRepository.UpdateStore(store);
        // Whoever changes the address gets the money of new invoices. SavedAddress is still the one from before.
        foreach (var asset in vm.Assets.Where(a => a.SavedAddress != vm.Address))
            logger.LogWarning("Tillstone: user {UserId} changed the {Currency} address of store {StoreId} from {OldAddress} to {NewAddress}",
                User.GetId(), asset.Code, store.Id, asset.SavedAddress ?? "none", vm.Address);

        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = localizer["Stellar settings saved."]
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    // Every asset with its saved address. The switch is the posted one, or the saved one when the form did not have it,
    // for example a page that was opened before an update added an asset.
    private List<StellarAssetSettings> LoadAssets(StoreData store, List<StellarAssetSettings> posted)
    {
        var blob = store.GetStoreBlob();
        return network.Assets.Select(asset =>
        {
            var config = store.GetPaymentMethodConfig<StellarPaymentMethodConfig>(asset.PaymentMethodId, handlers);
            return new StellarAssetSettings
            {
                Code = asset.Code,
                Asset = asset,
                SavedAddress = config?.Address,
                Enabled = posted.FirstOrDefault(p => p.Code == asset.Code)?.Enabled
                          ?? (config != null && !blob.IsExcluded(asset.PaymentMethodId))
            };
        }).ToList();
    }

    // Does the account exist on this Stellar network, and which assets can it hold?
    private async Task CheckAccount(StellarSettingsViewModel vm)
    {
        try
        {
            // Not RequestAborted: a merchant who closes the page while saving would then skip this check.
            var account = await horizon.GetAccount(vm.Address, System.Threading.CancellationToken.None);
            vm.AccountFound = account != null;
            if (account is null)
                return;
            foreach (var asset in vm.Assets.Where(a => a.Asset.Issuer.Length > 0))
                asset.HasTrustline = account.HasTrustline(asset.Asset);
        }
        catch (Exception)
        {
            vm.AccountCheckFailed = true;
        }
    }

    // The same limit per user as the refund screen: every check asks Horizon, and the listener shares Horizon's limit.
    private async Task<bool> IsRateLimited() =>
        !await rateLimits.Throttle(UIStellarWalletController.RateLimitZone, $"settings-{User.GetId()}", HttpContext.RequestAborted);
}
