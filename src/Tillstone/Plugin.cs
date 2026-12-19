using BTCPayServer;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Hosting;
using BTCPayServer.Payments;
using BTCPayServer.Services;
using BTCPayServer.Services.Rates;
using Microsoft.Extensions.DependencyInjection;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone;

public class Plugin : BaseBTCPayServerPlugin
{
    public const string Area = "Tillstone";
    public const string ViewsDirectory = "/Plugins/" + Area + "/Views";
    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    {
        new IBTCPayServerPlugin.PluginDependency { Identifier = nameof(BTCPayServer), Condition = ">=2.5.1" }
    };

    public override void Execute(IServiceCollection services)
    {
        services.AddUIExtension("checkout-end", $"{ViewsDirectory}/StellarCheckout.cshtml");
        services.AddUIExtension("store-wallets-nav", $"{ViewsDirectory}/StellarNav.cshtml");
        services.AddUIExtension("store-invoices-payments", $"{ViewsDirectory}/StellarPayments.cshtml");
        RegisterAsset(services, StellarAsset.Xlm, "XLM_X = XLM_BTC * BTC_X", "XLM_BTC = kraken(XLM_BTC)");
        RegisterAsset(services, StellarAsset.Usdc, "USDC_USD = 1", "USDC_BTC = USD_BTC", "USDC_X = USDC_BTC * BTC_X");
        services.AddHostedService<StellarListener>();
    }

    private static void RegisterAsset(IServiceCollection services, StellarAsset asset, params string[] rateRules)
    {
        services.AddCurrencyData(new CurrencyData
        {
            Code = asset.Code,
            Name = asset.Name,
            Divisibility = asset.Divisibility,
            Symbol = asset.Code,
            Crypto = true
        });
        services.AddSingleton(new DefaultRules(rateRules));
        services.AddDefaultPrettyName(asset.PaymentMethodId, asset.PrettyName);
        // Testnet explorer for now; mainnet comes with the network switch.
        services.AddTransactionLinkProvider(asset.PaymentMethodId, new DefaultTransactionLinkProvider("https://stellar.expert/explorer/testnet/tx/{0}"));
        services.AddSingleton(provider =>
            (IPaymentMethodHandler)ActivatorUtilities.CreateInstance(provider, typeof(StellarPaymentMethodHandler), asset));
        services.AddSingleton(provider =>
            (IPaymentLinkExtension)ActivatorUtilities.CreateInstance(provider, typeof(StellarPaymentLinkExtension), asset));
        services.AddSingleton(provider =>
            (ICheckoutModelExtension)ActivatorUtilities.CreateInstance(provider, typeof(StellarCheckoutModelExtension), asset));
    }
}
