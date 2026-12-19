using System.ComponentModel.DataAnnotations;

namespace Tillstone.Controllers;

public class StellarSettingsViewModel
{
    [Display(Name = "Stellar address (starts with G)")]
    public string Address { get; set; } = "";

    [Display(Name = "Accept XLM payments on Stellar")]
    public bool Enabled { get; set; }

    public bool? AccountFound { get; set; }
    public bool AccountCheckFailed { get; set; }
}
