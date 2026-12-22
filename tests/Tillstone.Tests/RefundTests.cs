using System.Collections.Concurrent;
using System.Globalization;
using BTCPayServer;
using HttpStatusCode = System.Net.HttpStatusCode;
using System.Reflection;
using System.Text;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using Jint;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Assets;
using StellarDotnetSdk.Memos;
using StellarDotnetSdk.Operations;
using StellarDotnetSdk.Transactions;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Tests;

public class RefundRulesTests
{
    private static StellarRefund Refund(string amount, StellarRefundStatus status) => new() { Amount = Dec(amount), Status = status };

    internal static decimal Dec(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    [Fact]
    public void PendingAndCompletedRefundsCountAndFailedOnesDoNot()
    {
        Assert.Equal(10m, StellarRefundRules.Refundable(10m, []));
        Assert.Equal(6.5m, StellarRefundRules.Refundable(10m,
        [
            Refund("1", StellarRefundStatus.Completed),
            Refund("2.5", StellarRefundStatus.Pending),
            Refund("4", StellarRefundStatus.Failed)
        ]));
        Assert.Equal(0m, StellarRefundRules.Refundable(1m, [Refund("2", StellarRefundStatus.Completed)]));
    }

    [Theory]
    [InlineData("10", "10")]
    [InlineData(" 0.0000001 ", "0.0000001")]
    public void AcceptsAnAmountUpToTheMaximum(string text, string expected)
    {
        Assert.Null(StellarRefundRules.ReadAmount(text, 10m, "XLM", NullStringLocalizer.Instance, out var amount));
        Assert.Equal(Dec(expected), amount);
    }

    [Theory]
    [InlineData("10.0000001", "At most 10 XLM of this payment can still be refunded.")]
    [InlineData("0", "Enter an amount above 0, with a dot for the decimals.")]
    [InlineData("-1", "Enter an amount above 0, with a dot for the decimals.")]
    [InlineData("1,5", "Enter an amount above 0, with a dot for the decimals.")]
    [InlineData("", "Enter an amount above 0, with a dot for the decimals.")]
    [InlineData(null, "Enter an amount above 0, with a dot for the decimals.")]
    [InlineData("1.00000001", "Stellar amounts have at most 7 decimals.")]
    public void RefusesAnyOtherAmount(string? text, string error) =>
        Assert.Equal(error, StellarRefundRules.ReadAmount(text, 10m, "XLM", NullStringLocalizer.Instance, out _));

    [Theory]
    [InlineData("9.0472822", "8.8663365")] // 8.866336556
    [InlineData("1", "0.98")]
    [InlineData("0.0000001", "0")]
    public void MinimumReceivedIsTwoPercentBelowTheQuoteRoundedDown(string quote, string expected) =>
        Assert.Equal(Dec(expected), StellarRefundRules.MinimumReceived(Dec(quote)));

    [Theory]
    [InlineData(-10, 5, false)] // Horizon's history starts before the refund, latest ledger 5 minutes after the limit
    [InlineData(-10, 6, true)]
    [InlineData(1, 6, false)] // Horizon no longer has the ledgers in which the refund may have arrived
    public void OnlyACompleteHistoryProvesThatARefundNeverArrived(int firstLedgerMinute, int latestLedgerMinuteAfterLimit, bool expected)
    {
        var created = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var refund = new StellarRefund { CreatedAt = created, ValidUntil = created.AddMinutes(5) };
        Assert.Equal(expected, StellarRefundRules.NeverArrived(refund, created.AddMinutes(firstLedgerMinute),
            refund.ValidUntil.AddMinutes(latestLedgerMinuteAfterLimit)));
    }
}

public class RefundDataTests
{
    private static readonly StellarPaymentMethodHandler Handler = new(StellarNetwork.Testnet.Usdc, NullLogger<StellarPaymentMethodHandler>.Instance);

    private static StellarPaymentData Parse(string json) =>
        (StellarPaymentData)((IPaymentMethodHandler)Handler).ParsePaymentDetails(JToken.Parse(json));

    [Theory]
    [InlineData("""{"transactionHash":"ab","from":"GA","paidWith":"0.4516373 XLM"}""")]
    [InlineData("""{"transactionHash":"ab","from":"GA","paidWith":"0.4516373 XLM","refunds":null}""")]
    [InlineData("""{"transactionHash":"ab","from":"GA","paidWith":"0.4516373 XLM","linkedByHand":true,"linkedByUserId":null}""")]
    public void APaymentStoredWithoutRefundsStillLoads(string json)
    {
        var details = Parse(json);
        Assert.Equal("ab", details.TransactionHash);
        Assert.Equal("0.4516373 XLM", details.PaidWith);
        Assert.Equal(1m, StellarRefundRules.Refundable(1m, details.Refunds));
        Assert.True(string.IsNullOrEmpty(details.LinkedByUserId));
    }

    // As stored before Tillstone kept who sent a refund, and from which wallet.
    [Fact]
    public void ARefundStoredWithoutItsSenderStillLoads()
    {
        var details = Parse("""{"transactionHash":"ab","from":"GA","refunds":[{"transactionHash":"cd","amount":"1.5","currency":"USDC","address":"GB","receives":"1.5 USDC","createdAt":1766404800,"validUntil":1766405100,"status":"completed"}]}""");
        var refund = Assert.Single(details.Refunds);
        Assert.Equal(("cd", 1.5m, "GB", StellarRefundStatus.Completed, "", ""),
            (refund.TransactionHash, refund.Amount, refund.Address, refund.Status, refund.From, refund.UserId));
        Assert.Equal(0.5m, StellarRefundRules.Refundable(2m, details.Refunds));
    }

    [Theory]
    [InlineData(StellarRefundStatus.Pending, "pending")]
    [InlineData(StellarRefundStatus.Completed, "completed")]
    [InlineData(StellarRefundStatus.Failed, "failed")]
    public void ARefundIsStoredWithItsStatusInWords(StellarRefundStatus status, string word)
    {
        var refund = new StellarRefund
        {
            TransactionHash = "cd", Amount = 1.0000001m, Currency = "USDC", Address = "GB", Receives = "at least 1 XLM",
            CreatedAt = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero), From = "GC", UserId = "user",
            ValidUntil = new DateTimeOffset(2026, 12, 22, 12, 5, 0, TimeSpan.Zero), Status = status
        };
        var json = JToken.FromObject(new StellarPaymentData { Refunds = [refund] }, Handler.Serializer);
        Assert.Equal(word, json["refunds"]![0]!["status"]!.Value<string>());

        var read = Assert.Single(Parse(json.ToString()).Refunds);
        Assert.Equal(("cd", 1.0000001m, "USDC", "GB", "at least 1 XLM", refund.CreatedAt, refund.ValidUntil, status, "GC", "user"),
            (read.TransactionHash, read.Amount, read.Currency, read.Address, read.Receives, read.CreatedAt, read.ValidUntil, read.Status, read.From, read.UserId));
    }
}

public class RefundControllerTests
{
    // The page checks this before anything is sent to the server.
    [Theory]
    [InlineData("{0}", true)]
    [InlineData(" {0} ", true)]
    [InlineData("my key {0}", true)]
    [InlineData("my key {1}", true)]
    [InlineData("{2}", false)]
    [InlineData("order 123", false)]
    public void ThePageRecognisesASecretKey(string format, bool expected)
    {
        var view = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PluginSource", "Plugins", "Tillstone", "Views", "StellarRefund.cshtml"));
        var condition = System.Text.RegularExpressions.Regex.Match(view, @"if \(!(/.+/i\.test\(input\.value.*\))\)\r?\n").Groups[1].Value;
        Assert.NotEmpty(condition);
        // A random key that is never used.
        var pair = KeyPair.Random();
        var page = new Engine().SetValue("value", string.Format(format, pair.SecretSeed, pair.SecretSeed!.Insert(20, " "), pair.AccountId));

        Assert.Equal(expected, page.Evaluate("const input = { value }; " + condition).AsBoolean());
    }

    [Fact]
    public void NeedsALoginThatMayModifyInvoicesAndAnAntiforgeryToken()
    {
        var controller = typeof(UIStellarRefundController);
        var authorize = Assert.Single(controller.GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal(AuthenticationSchemes.Cookie, authorize.AuthenticationSchemes);
        Assert.Equal(Policies.CanModifyInvoices, authorize.Policy);
        Assert.StartsWith("stores/{storeId}/tillstone/stellar/", controller.GetCustomAttribute<RouteAttribute>()!.Template);
        Assert.NotNull(controller.GetCustomAttribute<AutoValidateAntiforgeryTokenAttribute>());

        var actions = controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(["Build", "Refund", "Submit"], actions.Select(a => a.Name).Order());
        Assert.All(actions, a => Assert.Empty(a.GetCustomAttributes<AllowAnonymousAttribute>()));
        Assert.All(actions, a => Assert.Empty(a.GetCustomAttributes<IgnoreAntiforgeryTokenAttribute>()));
    }
}

[Collection(nameof(OwnHorizonCollection))]
public class RefundFlowTests
{
    private const string UsdcIssuer = "GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5";
    private const string EurcIssuer = "GB3Q6QDZYTHWT7E5PVS3W7FUT5GVAFC5KSZFFLPU25GO7VTC3NM2ZTVO";
    private static readonly StellarDotnetSdk.Network Testnet = StellarDotnetSdk.Network.Test();

    private readonly KeyPair merchant = KeyPair.Random();
    private readonly KeyPair customer = KeyPair.Random();
    private readonly FakeRefundHorizon horizon = new();
    private readonly FakeStore store = new();
    private readonly StellarRefundService service;
    // The language of the request. The service itself lives as long as the server.
    private Dictionary<string, string> language = [];

    // One invoice of store "store" with three payments: 10 XLM ("1"), 5 USDC ("2") and 5 EURC ("4").
    private readonly StellarRefundTarget xlmPayment = new("store", "invoice", "1");
    private readonly StellarRefundTarget usdcPayment = new("store", "invoice", "2");
    private readonly StellarRefundTarget eurcPayment = new("store", "invoice", "4");

    public RefundFlowTests()
    {
        var network = StellarNetwork.Testnet;
        horizon.AddAccount(merchant.AccountId, "100", "100", eurc: "100");
        horizon.AddAccount(customer.AccountId, "100", "0");
        var details = $$"""{"transactionHash":"ab","from":"{{customer.AccountId}}"}""";
        store.Add("1", network.Xlm, 10m, details);
        store.Add("2", network.Usdc, 5m, details);
        store.Add("4", network.Eurc, 5m, details);
        service = new StellarRefundService(store,
            new PaymentMethodHandlerDictionary(network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance))),
            network, new StellarDotnetSdk.Server(network.HorizonUrl, new HttpClient(horizon)), new HorizonClient(new HttpClient(horizon), network.HorizonUrl),
            new MemoryCache(new MemoryCacheOptions()), new TestLocalizer(text => language.GetValueOrDefault(text)), NullLogger<StellarRefundService>.Instance);
    }

    private StellarRefundRequest Request(string amount, string? address = null, string memoType = "text", string memo = "") =>
        new() { From = merchant.AccountId, Address = address ?? customer.AccountId, Amount = amount, MemoType = memoType, Memo = memo };

    private string Sign(string xdr)
    {
        var transaction = Transaction.FromEnvelopeXdr(xdr);
        transaction.Sign(merchant, Testnet);
        return transaction.ToEnvelopeXdrBase64();
    }

    private async Task<string> BuildAndSign(StellarRefundTarget target, string amount) =>
        Sign((await service.Build(target, Request(amount))).Xdr);

    private async Task<StellarRefundStatus> RefundNow(StellarRefundTarget target, string amount) =>
        (await service.Submit(target, await BuildAndSign(target, amount), "user")).Status;

    private async Task<decimal> Refundable(StellarRefundTarget target) => (await service.Find(target)).Refundable;

    private static async Task<string> Refused(Func<Task> action) => (await Assert.ThrowsAsync<StellarRefundException>(action)).Message;

    [Fact]
    public async Task RefundsTheFullAmount()
    {
        var proposal = await service.Build(xlmPayment, Request("10", memo: "123"));
        Assert.Equal(("10 XLM", "10 XLM", "at most 0.02 XLM", null, "123"),
            (proposal.Sends, proposal.Receives, proposal.Fee, proposal.Notice, proposal.Memo));
        Assert.Equal(StellarNetwork.Testnet.Passphrase, proposal.NetworkPassphrase);
        var transaction = Transaction.FromEnvelopeXdr(proposal.Xdr);
        var operation = Assert.IsType<PaymentOperation>(Assert.Single(transaction.Operations));
        Assert.Equal((customer.AccountId, "native", 10m),
            (operation.Destination.AccountId, operation.Asset.CanonicalName(), RefundRulesTests.Dec(operation.Amount)));
        Assert.Equal(merchant.AccountId, transaction.SourceAccount.AccountId);
        Assert.Equal("123", Assert.IsType<MemoText>(transaction.Memo).MemoTextValue);

        Assert.Equal(StellarRefundStatus.Completed, (await service.Submit(xlmPayment, Sign(proposal.Xdr), "user")).Status);

        var refund = Assert.Single((await service.Find(xlmPayment)).Details.Refunds);
        Assert.Equal((Assert.Single(horizon.Submitted), 10m, "XLM", customer.AccountId, StellarRefundStatus.Completed),
            (refund.TransactionHash, refund.Amount, refund.Currency, refund.Address, refund.Status));
        Assert.Equal(0m, await Refundable(xlmPayment));
        Assert.Equal(5m, await Refundable(usdcPayment));
        Assert.Equal("At most 0 XLM of this payment can still be refunded.", await Refused(() => service.Build(xlmPayment, Request("0.0000001"))));
    }

    [Fact]
    public async Task RefundsInParts()
    {
        Assert.Equal(StellarRefundStatus.Completed, await RefundNow(xlmPayment, "4"));
        Assert.Equal(6m, await Refundable(xlmPayment));
        Assert.Equal("At most 6 XLM of this payment can still be refunded.", await Refused(() => service.Build(xlmPayment, Request("6.0000001"))));
        Assert.Equal(StellarRefundStatus.Completed, await RefundNow(xlmPayment, "6"));
        Assert.Equal(2, (await service.Find(xlmPayment)).Details.Refunds.Count);
        Assert.Equal(0m, await Refundable(xlmPayment));
    }

    [Fact]
    public async Task RefusesMoreThanWasPaid()
    {
        Assert.Equal("At most 10 XLM of this payment can still be refunded.", await Refused(() => service.Build(xlmPayment, Request("10.0000001"))));
        Assert.Equal("At most 5 USDC of this payment can still be refunded.", await Refused(() => service.Build(usdcPayment, Request("10"))));
    }

    [Fact]
    public async Task TwoRequestsAtTheSameTimeNeverRefundMoreThanWasPaid()
    {
        var first = await BuildAndSign(xlmPayment, "6");
        var second = await BuildAndSign(xlmPayment, "7");
        store.Delay = TimeSpan.FromMilliseconds(50);

        var results = await Task.WhenAll(new[] { first, second }.Select(async xdr =>
        {
            try
            {
                return (await service.Submit(xlmPayment, xdr, "user")).Status.ToString();
            }
            catch (StellarRefundException e)
            {
                return e.Message;
            }
        }));

        Assert.Single(results, "Completed");
        Assert.Single(results, r => r.StartsWith("At most ") && r.EndsWith("Nothing was sent."));
        Assert.Single(horizon.Submitted);
        Assert.Single((await service.Find(xlmPayment)).Details.Refunds);
    }

    [Fact]
    public async Task TheSameRefundIsSentOnce()
    {
        var signed = await BuildAndSign(xlmPayment, "4");
        await service.Submit(xlmPayment, signed, "user");
        Assert.StartsWith("This refund was already sent.", await Refused(() => service.Submit(xlmPayment, signed, "user")));
        Assert.Single(horizon.Submitted);
        Assert.Equal(6m, await Refundable(xlmPayment));
    }

    [Fact]
    public async Task ProposesXlmWhenTheCustomerHasNoUsdcTrustline()
    {
        horizon.AddAccount(customer.AccountId, "100", null);
        horizon.Quotes = ["8.9367900", "9.0472822", "9.0013569"];
        var proposal = await service.Build(usdcPayment, Request("1"));

        Assert.Equal("1 USDC", proposal.Sends);
        Assert.Equal("at least 8.8663365 XLM (about 9.0472822 XLM at the current rate)", proposal.Receives);
        Assert.Contains("This address cannot receive 1 USDC", proposal.Notice);
        var operation = Assert.IsType<PathPaymentStrictSendOperation>(Assert.Single(Transaction.FromEnvelopeXdr(proposal.Xdr).Operations));
        Assert.Equal(("USDC:" + UsdcIssuer, 1m, "native", 8.8663365m, customer.AccountId),
            (operation.SendAsset.CanonicalName(), RefundRulesTests.Dec(operation.SendAmount), operation.DestAsset.CanonicalName(),
                RefundRulesTests.Dec(operation.DestMin), operation.Destination.AccountId));

        Assert.Equal(StellarRefundStatus.Completed, (await service.Submit(usdcPayment, Sign(proposal.Xdr), "user")).Status);
        var refund = Assert.Single((await service.Find(usdcPayment)).Details.Refunds);
        Assert.Equal((1m, "USDC", "at least 8.8663365 XLM"), (refund.Amount, refund.Currency, refund.Receives));
        Assert.Equal(4m, await Refundable(usdcPayment));
    }

    [Fact]
    public async Task EveryRequestGetsItsOwnLanguageAndAmountsStayTheSame()
    {
        // Dutch and French write a comma for the decimals.
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("nl-NL");
        horizon.AddAccount(customer.AccountId, "100", null);
        horizon.Quotes = ["9.0472822"];

        language = TranslationTests.Load("nl");
        var dutch = await service.Build(usdcPayment, Request("1.5"));
        language = TranslationTests.Load("fr");
        var french = await service.Build(usdcPayment, Request("1.5"));

        Assert.Equal(("1.5 USDC", "minstens 8.8663365 XLM (ongeveer 9.0472822 XLM tegen de huidige koers)", "hoogstens 0.02 XLM"), (dutch.Sends, dutch.Receives, dutch.Fee));
        Assert.StartsWith("Dit adres kan 1.5 USDC niet ontvangen", dutch.Notice);
        Assert.Equal(("1.5 USDC", "au moins 8.8663365 XLM (environ 9.0472822 XLM au taux actuel)", "au maximum 0.02 XLM"), (french.Sends, french.Receives, french.Fee));

        var (_, message) = await service.Submit(usdcPayment, Sign(french.Xdr), "user");
        Assert.Equal("Remboursement de 1.5 USDC envoyé.", message);
        // The next person who opens this payment can have another language.
        var refund = Assert.Single((await service.Find(usdcPayment)).Details.Refunds);
        Assert.Equal(("at least 8.8663365 XLM", "8.8663365 XLM"), (refund.Receives, refund.MinimumReceived));
    }

    [Fact]
    public async Task SendsUsdcWhenTheCustomerHasATrustline()
    {
        var proposal = await service.Build(usdcPayment, Request("5"));
        Assert.Equal(("5 USDC", "5 USDC", null), (proposal.Sends, proposal.Receives, proposal.Notice));
        var operation = Assert.IsType<PaymentOperation>(Assert.Single(Transaction.FromEnvelopeXdr(proposal.Xdr).Operations));
        Assert.Equal("USDC:" + UsdcIssuer, operation.Asset.CanonicalName());
    }

    [Fact]
    public async Task SendsEurcWhenTheCustomerHasATrustline()
    {
        horizon.AddAccount(customer.AccountId, "100", null, eurc: "0");
        var proposal = await service.Build(eurcPayment, Request("5"));
        Assert.Equal(("5 EURC", "5 EURC", null), (proposal.Sends, proposal.Receives, proposal.Notice));
        var operation = Assert.IsType<PaymentOperation>(Assert.Single(Transaction.FromEnvelopeXdr(proposal.Xdr).Operations));
        Assert.Equal(("EURC:" + EurcIssuer, 5m, customer.AccountId),
            (operation.Asset.CanonicalName(), RefundRulesTests.Dec(operation.Amount), operation.Destination.AccountId));

        Assert.Equal(StellarRefundStatus.Completed, (await service.Submit(eurcPayment, Sign(proposal.Xdr), "user")).Status);
        var refund = Assert.Single((await service.Find(eurcPayment)).Details.Refunds);
        Assert.Equal((5m, "EURC", ""), (refund.Amount, refund.Currency, refund.Receives));
        Assert.Equal((0m, 5m), (await Refundable(eurcPayment), await Refundable(usdcPayment)));
    }

    // A USDC trustline, or one for EURC of another issuer, cannot hold Circle's EURC.
    [Theory]
    [InlineData(null, false)]
    [InlineData("0", false)]
    [InlineData(null, true)]
    public async Task ProposesXlmWhenTheCustomerHasNoEurcTrustline(string? usdc, bool hasOtherEurc)
    {
        horizon.AddAccount(customer.AccountId, "100", usdc, eurc: hasOtherEurc ? "0" : null, eurcIssuer: KeyPair.Random().AccountId);
        horizon.PathAsset = StellarNetwork.Testnet.Eurc;
        horizon.Quotes = ["9.6972857", "9.6973119"];
        var proposal = await service.Build(eurcPayment, Request("1"));

        Assert.Equal(("1 EURC", "at least 9.5033656 XLM (about 9.6973119 XLM at the current rate)"), (proposal.Sends, proposal.Receives));
        Assert.StartsWith("This address cannot receive 1 EURC: it has no EURC trustline", proposal.Notice);
        var operation = Assert.IsType<PathPaymentStrictSendOperation>(Assert.Single(Transaction.FromEnvelopeXdr(proposal.Xdr).Operations));
        Assert.Equal(("EURC:" + EurcIssuer, 1m, "native", 9.5033656m),
            (operation.SendAsset.CanonicalName(), RefundRulesTests.Dec(operation.SendAmount), operation.DestAsset.CanonicalName(), RefundRulesTests.Dec(operation.DestMin)));
    }

    [Fact]
    public async Task ExplainsThatEurcCannotBeConvertedToXlm()
    {
        horizon.AddAccount(customer.AccountId, "100", null);
        horizon.PathAsset = StellarNetwork.Testnet.Eurc;
        Assert.Equal("This address cannot receive EURC, and EURC cannot be converted to XLM on Stellar right now. Ask the customer for an address that accepts EURC.",
            await Refused(() => service.Build(eurcPayment, Request("1"))));
    }

    [Fact]
    public async Task ProposesXlmWhenTheTrustlineHasNoRoom()
    {
        horizon.AddAccount(customer.AccountId, "100", "999", usdcLimit: "1000");
        horizon.Quotes = ["9"];
        Assert.NotNull((await service.Build(usdcPayment, Request("1.0000001"))).Notice);
        Assert.Null((await service.Build(usdcPayment, Request("1"))).Notice);
    }

    [Fact]
    public async Task RefusesAConversionThatCouldGiveTheCustomerNothing()
    {
        horizon.AddAccount(customer.AccountId, "100", null);
        horizon.Quotes = ["0.0000001"];
        Assert.StartsWith("0.0000001 USDC is too little to convert to XLM.", await Refused(() => service.Build(usdcPayment, Request("0.0000001"))));
        horizon.Quotes = [];
        Assert.Contains("cannot be converted to XLM", await Refused(() => service.Build(usdcPayment, Request("1"))));
    }

    [Fact]
    public async Task RefusesAnAddressThatDoesNotExist()
    {
        var unknown = KeyPair.Random().AccountId;
        Assert.Equal($"The address {unknown} does not exist on Stellar testnet, so it cannot receive a refund. Ask the customer for another address.",
            await Refused(() => service.Build(xlmPayment, Request("1", unknown))));
    }

    [Fact]
    public async Task RefusesASecretKeyAndTheStoresOwnAddress()
    {
        Assert.StartsWith("This looks like a secret key.", await Refused(() => service.Build(xlmPayment, Request("1", "SNOTAREALSECRETKEY"))));
        Assert.StartsWith("This is your own address.", await Refused(() => service.Build(xlmPayment, Request("1", merchant.AccountId))));
        Assert.StartsWith("This is your own address.", await Refused(() => service.Build(xlmPayment, Request("1", FakeStore.StoreAddress))));
    }

    [Fact]
    public async Task RefusesWhenTheMerchantsWalletHasTooLittle()
    {
        // 2 entries on the ledger plus 1 trustline keep 1.5 XLM in the account.
        horizon.AddAccount(merchant.AccountId, "11.5", "4");
        Assert.Equal("Your wallet can spend 10 XLM. This refund needs 10 XLM plus at most 0.02 XLM for the network fee.",
            await Refused(() => service.Build(xlmPayment, Request("10"))));
        Assert.Equal("Your wallet can spend 4 USDC. This refund needs 5 USDC.", await Refused(() => service.Build(usdcPayment, Request("5"))));
        horizon.AddAccount(merchant.AccountId, "1.5", "5");
        Assert.Equal("Your wallet needs at least 0.02 XLM to spend for the network fee.", await Refused(() => service.Build(usdcPayment, Request("5"))));
    }

    [Fact]
    public async Task AsksForAMemoWhenTheAddressRequiresOne()
    {
        horizon.AddAccount(customer.AccountId, "100", null, requiresMemo: true);
        Assert.StartsWith("This address only accepts payments with a memo.", await Refused(() => service.Build(xlmPayment, Request("1"))));

        var proposal = await service.Build(xlmPayment, Request("1", memoType: "id", memo: "18446744073709551615"));
        Assert.Equal("18446744073709551615 (ID)", proposal.Memo);
        Assert.Equal(ulong.MaxValue, Assert.IsType<MemoId>(Transaction.FromEnvelopeXdr(proposal.Xdr).Memo).IdValue);
    }

    [Fact]
    public async Task RefusesAMemoThatDoesNotFit()
    {
        Assert.Equal("A memo of the type ID is a whole number.", await Refused(() => service.Build(xlmPayment, Request("1", memoType: "id", memo: "abc"))));
        Assert.Equal("A text memo has at most 28 characters.", await Refused(() => service.Build(xlmPayment, Request("1", memo: new string('a', 29)))));
    }

    [Fact]
    public async Task RefusesAnyTransactionItDidNotBuild()
    {
        var proposal = await service.Build(xlmPayment, Request("1"));
        // The same refund, but to another address.
        var built = Transaction.FromEnvelopeXdr(proposal.Xdr);
        var changed = new TransactionBuilder(new Account(merchant.AccountId, built.SequenceNumber - 1))
            .SetFee(built.Fee)
            .AddOperation(new PaymentOperation(KeyPair.Random(), new AssetTypeNative(), "1"))
            .AddTimeBounds(built.TimeBounds!)
            .Build();
        changed.Sign(merchant, Testnet);

        Assert.StartsWith("This is not the refund that was prepared for this payment", await Refused(() => service.Submit(xlmPayment, changed.ToEnvelopeXdrBase64(), "user")));
        Assert.StartsWith("The signed transaction could not be read.", await Refused(() => service.Submit(xlmPayment, "not a transaction", "user")));
        Assert.StartsWith("The signed transaction could not be read.", await Refused(() => service.Submit(xlmPayment, proposal.Xdr, "user"))); // not signed
        Assert.Empty(horizon.Submitted);
        Assert.Empty((await service.Find(xlmPayment)).Details.Refunds);
    }

    [Fact]
    public async Task RefusesARefundThatWasBuiltForAnotherPayment()
    {
        var signed = await BuildAndSign(xlmPayment, "1");
        Assert.StartsWith("This is not the refund that was prepared for this payment", await Refused(() => service.Submit(usdcPayment, signed, "user")));
        Assert.Empty(horizon.Submitted);
        Assert.Equal(StellarRefundStatus.Completed, (await service.Submit(xlmPayment, signed, "user")).Status);
    }

    [Fact]
    public async Task ARefundThatArrivedAfterATimeoutBecomesCompleted()
    {
        horizon.OnSubmit = FakeRefundHorizon.Answer.ArrivesButTimesOut;
        Assert.Equal(StellarRefundStatus.Pending, await RefundNow(xlmPayment, "10"));
        Assert.Equal(StellarRefundStatus.Pending, Assert.Single((await service.Find(xlmPayment)).Details.Refunds).Status);
        Assert.Equal(0m, await Refundable(xlmPayment));

        var payment = await service.CheckPending(xlmPayment);
        Assert.Equal(StellarRefundStatus.Completed, Assert.Single(payment.Details.Refunds).Status);
        Assert.Equal(0m, await Refundable(xlmPayment));
    }

    [Fact]
    public async Task ARefundThatNeverArrivedCanBeMadeAgainOnlyLongAfterItsTimeLimit()
    {
        horizon.OnSubmit = FakeRefundHorizon.Answer.GetsLost;
        Assert.Equal(StellarRefundStatus.Pending, await RefundNow(xlmPayment, "10"));
        horizon.OnSubmit = FakeRefundHorizon.Answer.Arrives;

        foreach (var minutes in new[] { 0, 6, 9 }) // the time limit is after 5 minutes
        {
            horizon.LatestLedger = DateTimeOffset.UtcNow.AddMinutes(minutes);
            Assert.Equal("At most 0 XLM of this payment can still be refunded.", await Refused(() => service.Build(xlmPayment, Request("10"))));
        }

        horizon.LatestLedger = DateTimeOffset.UtcNow.AddMinutes(11);
        var payment = await service.CheckPending(xlmPayment);
        Assert.Equal(StellarRefundStatus.Failed, Assert.Single(payment.Details.Refunds).Status);
        Assert.Equal(10m, await Refundable(xlmPayment));
        // Not 10 again: in this test no time has passed, so that would be the very same transaction.
        Assert.Equal(StellarRefundStatus.Completed, await RefundNow(xlmPayment, "9"));
        Assert.Equal(1m, await Refundable(xlmPayment));
    }

    [Fact]
    public async Task ARefundStaysPendingWhileHorizonCannotAnswer()
    {
        horizon.OnSubmit = FakeRefundHorizon.Answer.GetsLost;
        await RefundNow(xlmPayment, "10");
        horizon.LatestLedger = DateTimeOffset.UtcNow.AddDays(1);
        horizon.Down = true;
        await service.CheckPending(xlmPayment);
        Assert.Equal(0m, await Refundable(xlmPayment));

        horizon.Down = false;
        horizon.FirstLedger = DateTimeOffset.UtcNow.AddMinutes(1); // history from before the refund is gone
        await service.CheckPending(xlmPayment);
        Assert.Equal(0m, await Refundable(xlmPayment));
    }

    [Theory]
    [InlineData("tx_failed", StellarRefundStatus.Failed, "10")]
    [InlineData("tx_bad_auth", StellarRefundStatus.Failed, "10")]
    [InlineData("tx_bad_seq", StellarRefundStatus.Pending, "0")] // could be this same transaction, sent twice
    [InlineData("", StellarRefundStatus.Pending, "0")]
    public async Task ARefusedRefundIsFailedOnlyWhenThatIsCertain(string code, StellarRefundStatus status, string refundable)
    {
        horizon.OnSubmit = FakeRefundHorizon.Answer.Refuses;
        horizon.RefusalCode = code;
        Assert.Equal(status, await RefundNow(xlmPayment, "10"));
        Assert.Equal(RefundRulesTests.Dec(refundable), await Refundable(xlmPayment));
    }

    [Fact]
    public async Task TheRefundIsStoredBeforeItIsSent()
    {
        var signed = await BuildAndSign(xlmPayment, "10");
        store.RefuseWrites = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.Submit(xlmPayment, signed, "user"));
        Assert.Empty(horizon.Submitted);

        store.RefuseWrites = false;
        var statusWhenSent = "";
        horizon.BeforeSubmit = () => statusWhenSent = store.Details("1")["refunds"]![0]!["status"]!.Value<string>()!;
        await service.Submit(xlmPayment, signed, "user");
        Assert.Equal("pending", statusWhenSent);
    }

    [Fact]
    public async Task AnotherStoreCannotReachThePayment()
    {
        var signed = await BuildAndSign(xlmPayment, "1");
        var fromOtherStore = xlmPayment with { StoreId = "other" };
        Assert.Null(await service.Find(fromOtherStore));
        Assert.Null(await service.CheckPending(fromOtherStore));
        Assert.Equal("This payment cannot be refunded here.", await Refused(() => service.Build(fromOtherStore, Request("1"))));
        Assert.Equal("This payment cannot be refunded here.", await Refused(() => service.Submit(fromOtherStore, signed, "user")));
        Assert.Empty(horizon.Submitted);
    }

    [Fact]
    public async Task OnlyASettledStellarPaymentOnThisInvoiceCanBeRefunded()
    {
        Assert.Null(await service.Find(xlmPayment with { InvoiceId = "unknown" }));
        Assert.Null(await service.Find(xlmPayment with { PaymentId = "3" }));
        store.SetStatus("1", PaymentStatus.Processing);
        Assert.Null(await service.Find(xlmPayment));
        store.SetStatus("1", PaymentStatus.Settled);
        store.SetPaymentMethod("1", "BTC-CHAIN");
        Assert.Null(await service.Find(xlmPayment));
    }
}

// Keeps payments the way BTCPay's database does: as JSON, written and read with BTCPay's own code.
public class FakeStore : IStellarRefundStore
{
    public const string StoreAddress = "GB2PI5GVFAWUYQ3MEWO5N5LVSRBFNN3XLM5QU6AMNJ37T6RW74GBSI2U";
    private readonly ConcurrentDictionary<string, PaymentData> payments = new();

    public TimeSpan Delay { get; set; }
    public bool RefuseWrites { get; set; }

    public void Add(string id, StellarAsset asset, decimal amount, string details) =>
        payments[id] = new PaymentData
        {
            Id = id, Amount = amount, Currency = asset.Code, Status = PaymentStatus.Settled, Created = DateTimeOffset.UtcNow
        }.SetBlob(asset.PaymentMethodId, new PaymentBlob { Destination = StoreAddress, Divisibility = 7, Details = JToken.Parse(details) });

    public JToken Details(string id) => JToken.Parse(payments[id].Blob2)["details"]!;
    public void SetStatus(string id, PaymentStatus status) => payments[id].Status = status;
    public void SetPaymentMethod(string id, string paymentMethodId) => payments[id].PaymentMethodId = paymentMethodId;

    public async Task<InvoiceEntity> GetInvoice(string invoiceId)
    {
        if (invoiceId != "invoice")
            return null!;
#pragma warning disable CS0618 // Payments is the only way to fill an invoice without a database
        var invoice = new InvoiceEntity { Id = invoiceId, StoreId = "store", Payments = payments.Values.Select(p => p.GetBlob()).ToList() };
#pragma warning restore CS0618
        await Task.Delay(Delay);
        return invoice;
    }

    public async Task SavePayment(PaymentEntity payment)
    {
        await Task.Delay(Delay);
        if (RefuseWrites)
            throw new InvalidOperationException("The database refuses writes.");
        payments[payment.Id].SetBlob(payment);
    }
}

// Answers the requests of refunds, the settings screen and the wallet button from memory, the way Horizon does.
public class FakeRefundHorizon : HttpMessageHandler
{
    public enum Answer { Arrives, ArrivesButTimesOut, GetsLost, Refuses }

    private readonly ConcurrentDictionary<string, string> accounts = new();
    private readonly ConcurrentDictionary<string, bool> transactions = new();

    public Answer OnSubmit { get; set; } = Answer.Arrives;
    public string RefusalCode { get; set; } = "tx_failed";

    // The XLM amounts that Horizon offers for PathAsset. Without any, there is no route.
    public string[] Quotes { get; set; } = [];
    public StellarAsset PathAsset { get; set; } = StellarNetwork.Testnet.Usdc;
    public bool Down { get; set; }
    public DateTimeOffset FirstLedger { get; set; } = DateTimeOffset.UtcNow.AddYears(-1);
    public DateTimeOffset LatestLedger { get; set; } = DateTimeOffset.UtcNow;
    public Action? BeforeSubmit { get; set; }
    public ConcurrentQueue<string> Submitted { get; } = new();

    public void AddAccount(string address, string xlm, string? usdc, string usdcLimit = "922337203685.4775807", bool requiresMemo = false,
        string? eurc = null, string? eurcIssuer = null)
    {
        var trustlines = Trustline(StellarNetwork.Testnet.Usdc, usdc, usdcLimit)
                         + Trustline(StellarNetwork.Testnet.Eurc with { Issuer = eurcIssuer ?? StellarNetwork.Testnet.Eurc.Issuer }, eurc, "922337203685.4775807");
        accounts[address] = $$"""
            { "_links":{ {{Links("self", "transactions", "operations", "payments", "effects", "offers", "trades", "data")}} },
              "id":"{{address}}","account_id":"{{address}}","paging_token":"{{address}}","sequence":"41",
              "subentry_count":{{(usdc is null ? 0 : 1) + (eurc is null ? 0 : 1)}},"num_sponsoring":0,"num_sponsored":0,
              "last_modified_ledger":1,"last_modified_time":"2026-12-22T00:00:00Z",
              "thresholds":{"low_threshold":0,"med_threshold":0,"high_threshold":0},
              "flags":{"auth_required":false,"auth_revocable":false,"auth_immutable":false,"auth_clawback_enabled":false},
              "signers":[],"data":{ {{(requiresMemo ? "\"config.memo_required\":\"MQ==\"" : "")}} },
              "balances":[ {{trustlines}} {"balance":"{{xlm}}","buying_liabilities":"0.0000000","selling_liabilities":"0.0000000","asset_type":"native"}] }
            """;
    }

    private static string Trustline(StellarAsset asset, string? balance, string limit) => balance is null
        ? ""
        : $$"""{ "balance":"{{balance}}","limit":"{{limit}}","buying_liabilities":"0.0000000","selling_liabilities":"0.0000000","is_authorized":true,"asset_type":"credit_alphanum4","asset_code":"{{asset.Code}}","asset_issuer":"{{asset.Issuer}}" },""";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Down)
            throw new HttpRequestException("Horizon is down.");
        var path = request.RequestUri!.AbsolutePath.Trim('/').Split('/');
        if (request.Method == HttpMethod.Post)
        {
            Assert.Equal(["transactions"], path);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return Submit(Transaction.FromEnvelopeXdr(System.Net.WebUtility.UrlDecode(body["tx=".Length..])));
        }
        return path switch
        {
            [""] => Json(Root()),
            ["accounts", var address] => accounts.TryGetValue(address, out var account) ? Json(account) : NotFound(),
            ["transactions", var hash] => transactions.TryGetValue(hash, out var successful) ? Json(TransactionJson(hash, successful)) : NotFound(),
            ["ledgers", "7"] => Json(LedgerJson()),
            ["paths", "strict-send"] => Json(PathsFromAssetJson(request.RequestUri.Query)),
            ["paths", "strict-receive"] => Json(PathsToAssetJson(request.RequestUri.Query)),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        };
    }

    private HttpResponseMessage Submit(Transaction transaction)
    {
        BeforeSubmit?.Invoke();
        var hash = Convert.ToHexStringLower(transaction.Hash(StellarDotnetSdk.Network.Test()));
        Submitted.Enqueue(hash);
        switch (OnSubmit)
        {
            case Answer.Arrives:
                transactions[hash] = true;
                return Json($$"""{"hash":"{{hash}}","ledger":100,"envelope_xdr":"","result_xdr":""}""");
            case Answer.ArrivesButTimesOut:
                transactions[hash] = true;
                return new HttpResponseMessage(HttpStatusCode.GatewayTimeout) { Content = new StringContent("{}") };
            case Answer.GetsLost:
                throw new TaskCanceledException("The request timed out.");
            default:
                var codes = RefusalCode.Length == 0 ? "" : $$""" "result_codes":{"transaction":"{{RefusalCode}}"} """;
                return Json($$"""{"status":400,"title":"Transaction Failed","extras":{ {{codes}} } }""", HttpStatusCode.BadRequest);
        }
    }

    private string Root() => $$"""
        { "_links":{ {{Links("account", "accounts", "account_transactions", "claimable_balances", "assets", "effects", "fee_stats", "friendbot", "ledger", "ledgers", "liquidity_pools", "offer", "offers", "operation", "operations", "order_book", "payments", "self", "strict_receive_paths", "strict_send_paths", "trade_aggregations", "trades", "transaction", "transactions")}} },
          "horizon_version":"1","core_version":"1","history_latest_ledger":100,"history_latest_ledger_closed_at":"{{Time(LatestLedger)}}",
          "history_elder_ledger":7,"core_latest_ledger":100,"network_passphrase":"Test SDF Network ; September 2015",
          "current_protocol_version":30,"core_supported_protocol_version":30,"supported_protocol_version":30 }
        """;

    private string LedgerJson() => $$"""
        { "_links":{ {{Links("effects", "operations", "payments", "self", "transactions")}} },
          "id":"7","sequence":7,"hash":"07","prev_hash":"06","paging_token":"7","closed_at":"{{Time(FirstLedger)}}",
          "successful_transaction_count":0,"failed_transaction_count":0,"operation_count":0,"tx_set_operation_count":0,
          "total_coins":"1.0","fee_pool":"1.0","base_fee_in_stroops":100,"base_reserve_in_stroops":5000000,"max_tx_set_size":1,
          "protocol_version":30,"header_xdr":"" }
        """;

    private static string TransactionJson(string hash, bool successful) => $$"""
        { "_links":{ {{Links("self", "account", "ledger", "operations", "effects", "precedes", "succeeds", "transaction")}} },
          "id":"{{hash}}","hash":"{{hash}}","paging_token":"1","successful":{{(successful ? "true" : "false")}},"ledger":100,
          "created_at":"2026-12-22T00:00:00Z","source_account":"G","source_account_sequence":"42","fee_account":"G",
          "fee_charged":"100","max_fee":"200000","operation_count":1,"envelope_xdr":"","result_xdr":"","fee_meta_xdr":"",
          "memo_type":"none","signatures":[] }
        """;

    private string PathsFromAssetJson(string query)
    {
        Assert.Contains("source_asset_code=" + PathAsset.Code, query);
        Assert.Contains("source_asset_issuer=" + PathAsset.Issuer, query);
        Assert.Contains("destination_assets=native", query);
        return PathsJson(q => $$"""{ "source_asset_type":"credit_alphanum4","source_amount":"1","destination_asset_type":"native","destination_amount":"{{q}}","path":[] }""");
    }

    private string PathsToAssetJson(string query)
    {
        Assert.Contains("destination_asset_code=" + PathAsset.Code, query);
        Assert.Contains("destination_asset_issuer=" + PathAsset.Issuer, query);
        Assert.Contains("source_assets=native", query);
        return PathsJson(q => $$"""{ "source_asset_type":"native","source_amount":"{{q}}","destination_asset_type":"credit_alphanum4","destination_amount":"1","path":[] }""");
    }

    private string PathsJson(Func<string, string> record) =>
        $$"""{ "_links":{ {{Links("self", "next", "prev")}} }, "_embedded":{ "records":[ {{string.Join(",", Quotes.Select(record))}} ] } }""";

    private static string Links(params string[] names) => string.Join(",", names.Select(n => $$""" "{{n}}":{"href":"https://horizon-testnet.stellar.org/"} """));

    private static string Time(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NotFound() => Json("""{"status":404,"title":"Resource Missing"}""", HttpStatusCode.NotFound);
}
