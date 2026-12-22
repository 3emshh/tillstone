using System.Reflection;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Models.InvoicingModels;
using BTCPayServer.Payments;
using BTCPayServer.Plugins;
using BTCPayServer.Rating;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Razor.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NBitcoin;
using NBXplorer;
using Newtonsoft.Json.Linq;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Tests;

// What BTCPay Server gets from the plugin: a listener that runs, places on its pages, links and a checkout.
public class PluginStartTests
{
    private const string Address = "GB2PI5GVFAWUYQ3MEWO5N5LVSRBFNN3XLM5QU6AMNJ37T6RW74GBSI2U";
    private const string Hash = "3389e9f0f1a65f19736cacf544c2e825313e8447f569233bb8db39aa607c8889";
    private const string Memo = "12345678901234567890";

    private static ServiceCollection Register(ChainName chain)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var bootstrap = new ServiceCollection().AddSingleton(new NBXplorerNetworkProvider(chain)).BuildServiceProvider();
        new Plugin().Execute(new PluginServiceCollection(services, bootstrap));
        return services;
    }

    // BTCPay starts every IHostedService together with the server.
    [Fact]
    public void TheListenerStartsWithTheServer() =>
        Assert.Contains(Register(ChainName.Regtest), s => s.ServiceType == typeof(IHostedService) && s.ImplementationType == typeof(StellarListener));

    [Theory]
    [InlineData("checkout-end", "StellarCheckout")]
    [InlineData("store-wallets-nav", "StellarNav")]
    [InlineData("store-invoices-payments", "StellarPayments")]
    public void EveryViewHasItsPlaceInBTCPay(string location, string view)
    {
        using var provider = Register(ChainName.Regtest).BuildServiceProvider();

        var extension = Assert.Single(provider.GetServices<IUIExtension>(), e => e.Location == location);

        Assert.Equal($"/Plugins/Tillstone/Views/{view}.cshtml", extension.Partial);
        Assert.Contains(extension.Partial, typeof(Plugin).Assembly.GetCustomAttributes<RazorCompiledItemAttribute>().Select(v => v.Identifier));
    }

    [Theory]
    [InlineData(nameof(ChainName.Mainnet), "public")]
    [InlineData(nameof(ChainName.Testnet), "testnet")]
    [InlineData(nameof(ChainName.Regtest), "testnet")]
    public void ATransactionLinkGoesToTheNetworkOfThePayment(string chain, string network)
    {
        using var provider = Register(new ChainName(chain)).BuildServiceProvider();
        var links = new TransactionLinkProviders(provider.GetServices<TransactionLinkProviders.Entry>(), null!);

        foreach (var asset in new[] { "XLM", "USDC", "EURC" })
            Assert.Equal($"https://stellar.expert/explorer/{network}/tx/{Hash}", links.GetTransactionLink(new PaymentMethodId($"{asset}-STELLAR"), Hash));
    }

    [Theory]
    [InlineData("XLM")]
    [InlineData("USDC")]
    [InlineData("EURC")]
    public void TheCheckoutShowsTheStellarScreenWithTheMemoOfTheInvoice(string asset)
    {
        using var provider = Register(ChainName.Regtest).BuildServiceProvider();
        var id = new PaymentMethodId($"{asset}-STELLAR");
        var invoice = new InvoiceEntity { Currency = "USD", Price = 10m };
        invoice.AddRate(new CurrencyPair(asset, "USD"), 1m);
        var prompt = new PaymentPrompt
        {
            ParentEntity = invoice, PaymentMethodId = id, Currency = asset, Divisibility = 7, Destination = Address,
            Details = new JObject { ["memo"] = Memo }
        };
        invoice.UpdateTotals();
        var model = new CheckoutModel { ShowPayInWalletButton = true };
        var handler = provider.GetServices<IPaymentMethodHandler>().Single(h => h.PaymentMethodId == id);

        provider.GetServices<ICheckoutModelExtension>().Single(c => c.PaymentMethodId == id)
            .ModifyCheckoutModel(new CheckoutModelContext(model, null!, null!, invoice, null!, prompt, handler));

        // The name of the Vue component in StellarCheckout.cshtml.
        Assert.Equal("TillstoneStellarCheckoutBody", model.CheckoutBodyComponentName);
        Assert.Equal(Memo, model.AdditionalData["stellarMemo"].Value<string>());
        Assert.StartsWith($"web+stellar:pay?destination={Address}&amount=10&", model.InvoiceBitcoinUrl);
        Assert.Contains($"&memo={Memo}&memo_type=MEMO_TEXT", model.InvoiceBitcoinUrl);
        Assert.Equal(model.InvoiceBitcoinUrl, model.InvoiceBitcoinUrlQR);
        Assert.False(model.ShowPayInWalletButton);
    }
}
