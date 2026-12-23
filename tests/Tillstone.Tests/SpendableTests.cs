using System.Text.Json;
using System.Text.Json.Nodes;
using BTCPayServer;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NicolasDorier.RateLimits;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Operations;
using StellarDotnetSdk.Transactions;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Tests;

// What an account can send. The wallet button and refunds use the same calculation.
[Collection(nameof(OwnHorizonCollection))]
public class SpendableTests(ListenerDatabase database)
{
    private static readonly StellarNetwork Network = StellarNetwork.Testnet;

    private readonly FakeRefundHorizon horizon = new();

    private static StellarAccount Account(string balances) => StellarAccount.Read(JsonDocument.Parse(
        $$"""{ "sequence":"1", "subentry_count":3, "num_sponsoring":2, "num_sponsored":1, "data":{}, "balances":[ {{balances}} ] }""").RootElement);

    private static string Usdc(string balance, string selling, bool authorized = true) =>
        $$"""{ "balance":"{{balance}}", "limit":"1000", "buying_liabilities":"0", "selling_liabilities":"{{selling}}", "is_authorized":{{(authorized ? "true" : "false")}}, "asset_type":"credit_alphanum4", "asset_code":"USDC", "asset_issuer":"{{Network.Usdc.Issuer}}" }""";

    [Theory]
    [InlineData("10.0000000", "0.0000000", true, "10")]
    [InlineData("10.0000000", "9.9999999", true, "0.0000001")]
    [InlineData("10.0000000", "10.0000000", true, "0")]
    [InlineData("10.0000000", "0.0000000", false, "0")] // the issuer froze this trustline
    public void AnAssetIsSpendableWhenNoOfferHoldsItAndTheIssuerAllowsIt(string balance, string selling, bool authorized, string expected) =>
        Assert.Equal(RefundRulesTests.Dec(expected), Account(Usdc(balance, selling, authorized)).Spendable(Network.Usdc));

    [Theory]
    [InlineData("10.0000000", "0.0000000", "7")] // a reserve of 0.5 for each of 2 + 3 + 2 - 1
    [InlineData("10.0000000", "6.5000000", "0.5")]
    [InlineData("2.0000000", "0.0000000", "0")]
    public void XlmIsSpendableAboveTheReserve(string balance, string selling, string expected) =>
        Assert.Equal(RefundRulesTests.Dec(expected),
            Account($$"""{ "balance":"{{balance}}", "buying_liabilities":"0", "selling_liabilities":"{{selling}}", "asset_type":"native" }""").Spendable(Network.Xlm));

    [Fact]
    public void AnAssetWithoutATrustlineIsNotSpendable() => Assert.Equal(0, Account(Usdc("10", "0")).Spendable(Network.Eurc));

    // An invoice of 10 USDC, paid by a wallet that has exactly 10 USDC.
    [Theory]
    [InlineData("selling_liabilities", "\"0.0000001\"")]
    [InlineData("is_authorized", "false")]
    public async Task TheWalletButtonDoesNotUseUsdcThatTheCustomerCannotSend(string field, string value)
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var customer = KeyPair.Random().AccountId;
        horizon.AddAccount(customer, "100", "10");
        horizon.Quotes = ["97"];
        var http = new HttpClient(new ChangedAnswers(horizon, (path, answer) =>
        {
            if (path.StartsWith("/accounts/"))
                answer["balances"]![0]![field] = JsonNode.Parse(value);
        }));
        var invoices = database.Tester.GetInvoiceRepository();
        var handlers = new PaymentMethodHandlerDictionary(Network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance)));
        var invoice = await database.CreateInvoice(invoices, handlers, KeyPair.Random().AccountId);
        var rateLimits = new ServiceCollection().AddRateLimits().BuildServiceProvider();
        new Plugin().Execute(null!, rateLimits);
        var controller = new UIStellarWalletController(invoices, Network, new StellarDotnetSdk.Server(Network.HorizonUrl, http),
            new HorizonClient(http, Network.HorizonUrl), rateLimits.GetRequiredService<IRateLimitService>(), NullStringLocalizer.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = Assert.IsType<OkObjectResult>(await controller.Build(invoice.Id, new UIStellarWalletController.BuildRequest
        {
            PaymentMethodId = Network.Usdc.PaymentMethodId.ToString(), From = customer
        }));

        var answer = JObject.FromObject(result.Value!);
        Assert.Equal("Approve the payment in your wallet: at most 98.94 XLM.", answer.Value<string>("approve"));
        Assert.IsType<PathPaymentStrictReceiveOperation>(Assert.Single(Transaction.FromEnvelopeXdr(answer.Value<string>("xdr")!).Operations));
    }
}
