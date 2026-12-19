using BTCPayServer.Payments;

namespace Tillstone.Payments;

public record StellarAsset(string Code, string Name, string Issuer, int Divisibility, string PrettyName)
{
    public PaymentMethodId PaymentMethodId => new($"{Code}-STELLAR");

    public static readonly StellarAsset Xlm = new("XLM", "Stellar Lumens", "", 7, "Stellar (XLM)");
}
