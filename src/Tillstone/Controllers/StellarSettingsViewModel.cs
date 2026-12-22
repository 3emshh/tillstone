using System.ComponentModel.DataAnnotations;

namespace Tillstone.Controllers;

public class StellarSettingsViewModel
{
    [Display(Name = "Stellar address (starts with G)")]
    public string Address { get; set; } = "";

    [Display(Name = "Accept XLM")]
    public bool XlmEnabled { get; set; }

    [Display(Name = "Accept USDC (Circle)")]
    public bool UsdcEnabled { get; set; }

    // The USDC address when it is not the same as the XLM address. The screen only edits one address for both.
    public string OtherUsdcAddress { get; set; }

    [Display(Name = "Use one address for both XLM and USDC")]
    public bool ReplaceBothAddresses { get; set; }

    public bool? AccountFound { get; set; }
    public bool AccountCheckFailed { get; set; }
    public bool? HasUsdcTrustline { get; set; }
}
