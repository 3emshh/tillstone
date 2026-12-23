using System.Security.Claims;
using AngleSharp.Html.Parser;
using BTCPayServer;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NicolasDorier.RateLimits;
using StellarDotnetSdk.Accounts;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Tests;

// What the merchant sees when the refund page opens.
public class RefundPageTests
{
    private const string Contract = HorizonRecords.Contract;
    private static readonly StellarNetwork Network = StellarNetwork.Testnet;
    private static readonly KeyPair Customer = KeyPair.Random();
    private static readonly string Muxed = new MuxedAccountMed25519(Customer, 7).Address;

    private readonly FakeStore store = new();

    private async Task<StellarRefundViewModel> Open(string details)
    {
        store.Add("1", Network.Xlm, 10m, details);
        var http = new HttpClient(new FakeRefundHorizon());
        var handlers = new PaymentMethodHandlerDictionary(Network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance)));
        var service = new StellarRefundService(store, handlers, Network, new StellarDotnetSdk.Server(Network.HorizonUrl, http), new HorizonClient(http, Network.HorizonUrl),
            new MemoryCache(new MemoryCacheOptions()), NullStringLocalizer.Instance, NullLogger<StellarRefundService>.Instance);
        var controller = new UIStellarRefundController(service, new TransactionLinkProviders([], null!), null!, NullStringLocalizer.Instance);
        return Assert.IsType<StellarRefundViewModel>(Assert.IsType<ViewResult>(await controller.Refund("store", "invoice", "1")).Model);
    }

    public static TheoryData<string, string, string, string> Senders => new()
    {
        // Stored before Tillstone kept the muxed address.
        { "en", $$"""{"transactionHash":"ab","from":"{{Customer.AccountId}}"}""", Customer.AccountId, "Filled in with the address the payment came from." },
        { "en", $$"""{"transactionHash":"ab","from":"{{Customer.AccountId}}","fromMuxed":null}""", Customer.AccountId, "Filled in with the address the payment came from." },
        { "en", $$"""{"transactionHash":"ab","from":"{{Customer.AccountId}}","fromMuxed":""}""", Customer.AccountId, "Filled in with the address the payment came from." },
        { "en", $$"""{"transactionHash":"ab","from":"{{Contract}}","fromMuxed":""}""", "", "This payment came from a contract, so ask the customer for the address." },
        { "en", Shared, "", "This payment came from a shared account, for example of an exchange. Ask the customer for the right address and memo." },
        { "nl", Shared, "", "Deze betaling kwam van een gedeeld account, bijvoorbeeld van een exchange. Vraag de klant om het juiste adres en de juiste memo." },
        { "fr", Shared, "", "Ce paiement vient d'un compte partagé, par exemple celui d'une plateforme d'échange. Demandez au client la bonne adresse et le bon memo." }
    };

    private static string Shared => $$"""{"transactionHash":"ab","from":"{{Customer.AccountId}}","fromMuxed":"{{Muxed}}"}""";

    [Theory]
    [MemberData(nameof(Senders))]
    public async Task TheAddressIsOnlyFilledInWhenTheMoneyCanGoBackThere(string language, string details, string address, string explanation)
    {
        var html = await ViewRenderer.Render("StellarRefund", await Open(details), language == "en" ? NullStringLocalizer.Instance : TestLocalizer.For(language));

        var input = new HtmlParser().ParseDocument(html).GetElementById("Address")!;
        Assert.Equal((address, explanation), (input.GetAttribute("value"), input.NextElementSibling!.TextContent));
    }
}
