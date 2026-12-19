using System.ComponentModel.DataAnnotations;

namespace Tillstone.Controllers;

public class StellarSettingsViewModel
{
    [Display(Name = "Stellar address (starts with G)")]
    public string Address { get; set; } = "";

    [Display(Name = "Accept XLM")]
    public bool XlmEnabled { get; set; }

    [Display(Name = "Accept USDC (Circle, testnet)")]
    public bool UsdcEnabled { get; set; }

    public bool? AccountFound { get; set; }
    public bool AccountCheckFailed { get; set; }
    public bool? HasUsdcTrustline { get; set; }
}
