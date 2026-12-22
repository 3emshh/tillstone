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
        // Follow BTCPay Server's own network, as its Bitcoin support and the Monero plugin do.
        var chain = ((BTCPayServer.Plugins.PluginServiceCollection)services).BootstrapServices
            .GetRequiredService<NBXplorer.NBXplorerNetworkProvider>().NetworkType;
        var network = chain == NBitcoin.ChainName.Mainnet ? StellarNetwork.Mainnet : StellarNetwork.Testnet;
        services.AddSingleton(network);
        // One HttpClient for the whole plugin. The SDK keeps its HttpClient in a static field per request
        // type, so a client per request would replace the client of requests that are still running.
        // It is not a service of its own, because other parts of BTCPay that ask for an HttpClient would get it too.
        var http = new StellarDotnetSdk.Requests.DefaultStellarSdkHttpClient();
        services.AddSingleton(_ => new StellarDotnetSdk.Server(network.HorizonUrl, http));
        services.AddSingleton(_ => new HorizonClient(http, network.HorizonUrl));

        services.AddDefaultTranslations(EnglishTexts.All);
        services.AddPluginTranslations(GetType().Assembly);
        services.AddUIExtension("checkout-end", $"{ViewsDirectory}/StellarCheckout.cshtml");
        services.AddUIExtension("store-wallets-nav", $"{ViewsDirectory}/StellarNav.cshtml");
        services.AddUIExtension("store-invoices-payments", $"{ViewsDirectory}/StellarPayments.cshtml");
        RegisterAsset(services, network, network.Xlm, "XLM_X = XLM_BTC * BTC_X", "XLM_BTC = kraken(XLM_BTC)");
        RegisterAsset(services, network, network.Usdc, "USDC_USD = 1", "USDC_BTC = USD_BTC", "USDC_X = USDC_BTC * BTC_X");
        RegisterAsset(services, network, network.Eurc, "EURC_EUR = 1", "EURC_BTC = EUR_BTC", "EURC_X = EURC_BTC * BTC_X");
        services.AddSingleton<StellarPaymentRecorder>();
        services.AddHostedService<StellarListener>();
        services.AddSingleton<StellarPaymentLinkService>();
        services.AddSingleton<IStellarRefundStore, StellarRefundStore>();
        services.AddSingleton<StellarRefundService>();
    }

    public override void Execute(Microsoft.AspNetCore.Builder.IApplicationBuilder applicationBuilder, System.IServiceProvider applicationBuilderApplicationServices)
    {
        // The wallet endpoints are public and ask Horizon. One visitor gets 10 calls at once and all visitors together
        // get 30, both followed by one every 6 seconds. That leaves the listener the Horizon requests it needs.
        var rateLimits = applicationBuilderApplicationServices.GetRequiredService<NicolasDorier.RateLimits.IRateLimitService>();
        rateLimits.SetZone($"zone={Controllers.UIStellarWalletController.RateLimitZone} rate=10r/min burst=10 nodelay");
        rateLimits.SetZone($"zone={Controllers.UIStellarWalletController.ServerRateLimitZone} rate=10r/min burst=30 nodelay");
    }

    private static void RegisterAsset(IServiceCollection services, StellarNetwork network, StellarAsset asset, params string[] rateRules)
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
        services.AddTransactionLinkProvider(asset.PaymentMethodId, new DefaultTransactionLinkProvider(network.ExplorerTxUrl));
        services.AddSingleton(provider =>
            (IPaymentMethodHandler)ActivatorUtilities.CreateInstance(provider, typeof(StellarPaymentMethodHandler), asset));
        services.AddSingleton(provider =>
            (IPaymentLinkExtension)ActivatorUtilities.CreateInstance(provider, typeof(StellarPaymentLinkExtension), asset));
        services.AddSingleton(provider =>
            (ICheckoutModelExtension)ActivatorUtilities.CreateInstance(provider, typeof(StellarCheckoutModelExtension), asset));
    }
}
