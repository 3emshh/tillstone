using BTCPayServer;
using BTCPayServer.Plugins;
using BTCPayServer.Rating;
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
    public void OneUsdcIsOneDollar()
    {
        var rules = new DefaultRulesCollection(Registered<DefaultRules>(Register(ChainName.Regtest))).Consolidated;

        var rule = rules.GetRuleFor(CurrencyPair.Parse("USDC_USD"));

        Assert.True(rule.Reevaluate());
        Assert.Equal((1m, 1m), (rule.BidAsk.Bid, rule.BidAsk.Ask));
    }
}
