using BTCPayServer;
using BTCPayServer.Payments;
using BTCPayServer.Plugins;
using BTCPayServer.Rating;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.DependencyInjection;
using NBitcoin;
using NBXplorer;
using Tillstone.Payments;

namespace Tillstone.Tests;

// What the plugin registers in BTCPay Server.
public class PluginRegistrationTests
{
    private static ServiceCollection Register(ChainName chain)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var bootstrap = new ServiceCollection().AddSingleton(new NBXplorerNetworkProvider(chain)).BuildServiceProvider();
        new Plugin().Execute(new PluginServiceCollection(services, bootstrap));
        return services;
    }

    private static IEnumerable<T> Registered<T>(ServiceCollection services) => services.Select(s => s.ServiceType == typeof(T) ? s.ImplementationInstance : null).OfType<T>();

    public static TheoryData<string, string> Networks => new()
    {
        { nameof(ChainName.Mainnet), "mainnet" },
        { nameof(ChainName.Testnet), "testnet" },
        { nameof(ChainName.Regtest), "testnet" }
    };

    [Theory]
    [MemberData(nameof(Networks))]
    public void UsesStellarMainnetOnlyWhenBTCPayRunsOnMainnet(string chain, string network) =>
        Assert.Equal(network, Assert.Single(Registered<StellarNetwork>(Register(new ChainName(chain)))).Name);

    [Fact]
    public void RegistersEveryAssetAsAPaymentMethod()
    {
        using var provider = Register(ChainName.Regtest).BuildServiceProvider();

        string[] expected = ["XLM-STELLAR", "USDC-STELLAR", "EURC-STELLAR"];
        Assert.Equal(expected, provider.GetServices<IPaymentMethodHandler>().Select(h => h.PaymentMethodId.ToString()));
        Assert.Equal(expected, provider.GetServices<IPaymentLinkExtension>().Select(l => l.PaymentMethodId.ToString()));
        Assert.Equal(expected, provider.GetServices<ICheckoutModelExtension>().Select(c => c.PaymentMethodId.ToString()));
    }

    // With kraken as the store's exchange. Its bid and ask differ, so without a fixed rate 10 EUR would not be exactly 10 EURC.
    [Theory]
    [InlineData("EURC", "EUR", "10")]
    [InlineData("EURC", "USD", "8.6208621")] // 10 / (58000 / 50001), rounded up
    [InlineData("USDC", "USD", "10")]
    [InlineData("USDC", "EUR", "11.6002")] // 10 / (50000 / 58001)
    public void AnInvoiceOfTenAsksForTheRightAmount(string asset, string currency, string expected)
    {
        var rules = new DefaultRulesCollection(Registered<DefaultRules>(Register(ChainName.Regtest))).WithPreferredExchange("kraken");
        var pair = new CurrencyPair(asset, currency);
        var rule = rules.GetRuleFor(pair);
        rule.ExchangeRates.SetRate("kraken", CurrencyPair.Parse("BTC_EUR"), new BidAsk(50000m, 50001m));
        rule.ExchangeRates.SetRate("kraken", CurrencyPair.Parse("BTC_USD"), new BidAsk(58000m, 58001m));
        Assert.True(rule.Reevaluate());

        var invoice = new InvoiceEntity { Currency = currency, Price = 10m };
        invoice.AddRate(pair, rule.BidAsk!.Bid);
        var prompt = new PaymentPrompt { ParentEntity = invoice, PaymentMethodId = new PaymentMethodId($"{asset}-STELLAR"), Currency = asset, Divisibility = 7 };
        invoice.UpdateTotals();

        Assert.Equal(RefundRulesTests.Dec(expected), prompt.Calculate().Due);
    }

    [Fact]
    public void OneUsdcIsOneDollar()
    {
        var rules = new DefaultRulesCollection(Registered<DefaultRules>(Register(ChainName.Regtest))).Consolidated;

        var rule = rules.GetRuleFor(CurrencyPair.Parse("USDC_USD"));

        Assert.True(rule.Reevaluate());
        Assert.Equal((1m, 1m), (rule.BidAsk.Bid, rule.BidAsk.Ask));
    }
}
