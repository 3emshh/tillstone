using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Tillstone.Payments;

namespace Tillstone.Controllers;

public class StellarSettingsViewModel
{
    [Display(Name = "Stellar address (starts with G)")]
    public string Address { get; set; } = "";

    // One for each asset of the network, in the same order.
    public List<StellarAssetSettings> Assets { get; set; } = new();

    // BTCPay's API can give each asset its own address. The screen only edits one address for all of them.
    public bool AddressesDiffer => Assets.Select(a => a.SavedAddress).Where(a => a != null).Distinct().Count() > 1;

    [Display(Name = "Use one address for all assets")]
    public bool ReplaceAllAddresses { get; set; }

    public bool? AccountFound { get; set; }
    public bool AccountCheckFailed { get; set; }

    // The user opened this page too often in a short time.
    [BindNever]
    public bool AccountCheckSkipped { get; set; }

    // Why nothing was saved, when that is not about one of the fields.
    [BindNever]
    public string Error { get; set; }
}

public class StellarAssetSettings
{
    public string Code { get; set; } = "";
    public bool Enabled { get; set; }

    [BindNever]
    public StellarAsset Asset { get; set; }

    // Null when the store never saved an address for this asset.
    [BindNever]
    public string SavedAddress { get; set; }

    // Null when it is not known, and for XLM, which needs no trustline.
    [BindNever]
    public bool? HasTrustline { get; set; }
}
