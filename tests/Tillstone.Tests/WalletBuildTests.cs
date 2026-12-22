using BTCPayServer.Services.Invoices;
using BTCPayServer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NicolasDorier.RateLimits;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Memos;
using StellarDotnetSdk.Operations;
using StellarDotnetSdk.Transactions;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Tests;

// The payment that the wallet button prepares for an invoice of 10 USDC or 10 EURC.
[Collection(nameof(OwnHorizonCollection))]
public class WalletBuildTests(ListenerDatabase database)
{
    private static readonly StellarNetwork Network = StellarNetwork.Testnet;

    private readonly FakeRefundHorizon horizon = new();
    private readonly string customer = KeyPair.Random().AccountId;
    private readonly string store = KeyPair.Random().AccountId;

    private static StellarAsset Asset(string code) => Network.Assets.Single(a => a.Code == code);

    private void GiveCustomer(string code, string? balance) =>
        horizon.AddAccount(customer, "100", code == "USDC" ? balance : null, eurc: code == "EURC" ? balance : null);

    private async Task<(int? Status, JObject Answer, string Memo)> Build(string code)
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        horizon.PathAsset = Asset(code);
        var invoices = database.Tester.GetInvoiceRepository();
        var handlers = new PaymentMethodHandlerDictionary(Network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance)));
        var invoice = await database.CreateInvoice(invoices, handlers, store);
        var rateLimits = new ServiceCollection().AddRateLimits().BuildServiceProvider();
        new Plugin().Execute(null!, rateLimits);
        var controller = new UIStellarWalletController(invoices, Network, new StellarDotnetSdk.Server(Network.HorizonUrl, new HttpClient(horizon)),
            new HorizonClient(new HttpClient(horizon), Network.HorizonUrl), rateLimits.GetRequiredService<IRateLimitService>(), NullStringLocalizer.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = Assert.IsAssignableFrom<ObjectResult>(await controller.Build(invoice.Id, new UIStellarWalletController.BuildRequest
        {
            PaymentMethodId = Asset(code).PaymentMethodId.ToString(), From = customer
        }));
        return (result.StatusCode, JObject.FromObject(result.Value!), StellarPaymentMethodHandler.MemoForInvoice(invoice.Id));
    }

    private static T OperationOf<T>(JObject answer, string memo) where T : Operation
    {
        var transaction = Transaction.FromEnvelopeXdr(answer.Value<string>("xdr")!);
        Assert.Equal(memo, Assert.IsType<MemoText>(transaction.Memo).MemoTextValue);
        return Assert.IsType<T>(Assert.Single(transaction.Operations));
    }

    [Theory]
    [InlineData("USDC", "GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5")]
    [InlineData("EURC", "GB3Q6QDZYTHWT7E5PVS3W7FUT5GVAFC5KSZFFLPU25GO7VTC3NM2ZTVO")]
    public async Task PaysWithTheAssetWhenTheWalletHasEnough(string code, string issuer)
    {
        GiveCustomer(code, "10.0000000");

        var (status, answer, memo) = await Build(code);

        Assert.Equal((200, $"Approve the payment in your wallet: 10 {code}."), (status, answer.Value<string>("approve")));
        var payment = OperationOf<PaymentOperation>(answer, memo);
        Assert.Equal(($"{code}:{issuer}", 10m, store),
            (payment.Asset.CanonicalName(), RefundRulesTests.Dec(payment.Amount), payment.Destination.AccountId));
    }

    [Theory]
    [InlineData("USDC", null, "GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5")]
    [InlineData("EURC", null, "GB3Q6QDZYTHWT7E5PVS3W7FUT5GVAFC5KSZFFLPU25GO7VTC3NM2ZTVO")]
    [InlineData("EURC", "9.9999999", "GB3Q6QDZYTHWT7E5PVS3W7FUT5GVAFC5KSZFFLPU25GO7VTC3NM2ZTVO")]
    public async Task PaysWithXlmWhenTheWalletHasTooLittle(string code, string? balance, string issuer)
    {
        GiveCustomer(code, balance);
        horizon.Quotes = ["97.0000000", "96.9728571"];

        var (status, answer, memo) = await Build(code);

        Assert.Equal((200, "Approve the payment in your wallet: at most 98.9123143 XLM."), (status, answer.Value<string>("approve")));
        var payment = OperationOf<PathPaymentStrictReceiveOperation>(answer, memo);
        Assert.Equal(("native", 98.9123143m, $"{code}:{issuer}", 10m, store),
            (payment.SendAsset.CanonicalName(), RefundRulesTests.Dec(payment.SendMax), payment.DestAsset.CanonicalName(),
                RefundRulesTests.Dec(payment.DestAmount), payment.Destination.AccountId));
    }

    [Fact]
    public async Task EurcOfAnotherIssuerIsNotUsedToPay()
    {
        horizon.AddAccount(customer, "100", null, eurc: "1000", eurcIssuer: KeyPair.Random().AccountId);
        horizon.Quotes = ["97"];

        var (_, answer, memo) = await Build("EURC");

        OperationOf<PathPaymentStrictReceiveOperation>(answer, memo);
    }

    [Theory]
    [InlineData("USDC")]
    [InlineData("EURC")]
    public async Task TellsTheCustomerWhichAssetIsNeededWhenThereIsNoRoute(string code)
    {
        GiveCustomer(code, null);

        var (status, answer, _) = await Build(code);

        Assert.Equal(400, status);
        Assert.Equal($"To pay this invoice you need 10 {code}. Your wallet has less, and Stellar cannot convert XLM to {code} right now.",
            answer.Value<string>("error"));
    }
}
