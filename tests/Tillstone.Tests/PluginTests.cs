using System.Globalization;
using Tillstone.Payments;
using Tillstone.Services;
using BTCPayServer.Client.Models;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Assets;
using StellarDotnetSdk.Memos;
using StellarDotnetSdk.Operations;
using StellarDotnetSdk.Transactions;
using Tillstone.Controllers;

namespace Tillstone.Tests;

public class StellarAddressTests
{
    // Public testnet address of the demo merchant.
    private const string ValidAddress = "GB2PI5GVFAWUYQ3MEWO5N5LVSRBFNN3XLM5QU6AMNJ37T6RW74GBSI2U";

    [Fact]
    public void AcceptsAPublicAddress()
    {
        Assert.Null(StellarAddress.Validate(ValidAddress));
        Assert.Null(StellarAddress.Validate("  " + ValidAddress + "  "));
    }

    [Fact]
    public void WarnsWhenASecretKeyIsPasted()
    {
        var error = StellarAddress.Validate("SNOTAREALSECRETKEY");
        Assert.NotNull(error);
        Assert.Contains("secret key", error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("GB2PI5GVFAWUYQ4MEWO5N5LVSRBFNN3XLM5QU6AMNJ37T6RW74GBSI2U")] // one character changed, so the checksum fails
    public void RejectsInvalidAddresses(string address)
    {
        Assert.Equal("Enter a valid public Stellar address (starts with G).", StellarAddress.Validate(address));
    }

    [Fact]
    public void RejectsNull()
    {
        Assert.NotNull(StellarAddress.Validate(null!));
    }
}

public class MemoTests
{
    [Fact]
    public void MemoMatchesTheOneUsedOnTestnet()
    {
        // Invoice Q15vr8nPLgdL7yMN3BQMTC was paid on testnet with this memo.
        Assert.Equal("10493967583385401184", StellarPaymentMethodHandler.MemoForInvoice("Q15vr8nPLgdL7yMN3BQMTC"));
    }

    [Fact]
    public void EachInvoiceGetsItsOwnMemoThatFitsATextMemo()
    {
        var first = StellarPaymentMethodHandler.MemoForInvoice("FnjpPm6qJyLjrDAH8DLPtx");
        var second = StellarPaymentMethodHandler.MemoForInvoice("Q15vr8nPLgdL7yMN3BQMTC");
        Assert.NotEqual(first, second);
        Assert.Equal(first, StellarPaymentMethodHandler.MemoForInvoice("FnjpPm6qJyLjrDAH8DLPtx"));
        Assert.True(ulong.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out _));
        Assert.True(first.Length <= 28); // a Stellar text memo holds at most 28 bytes
    }
}

public class StellarAssetTests
{
    private const string UsdcIssuer = "GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5";
    private const string OtherIssuer = "GB2PI5GVFAWUYQ3MEWO5N5LVSRBFNN3XLM5QU6AMNJ37T6RW74GBSI2U";

    [Fact]
    public void PaymentMethodIds()
    {
        Assert.Equal("XLM-STELLAR", StellarNetwork.Testnet.Xlm.PaymentMethodId.ToString());
        Assert.Equal("USDC-STELLAR", StellarNetwork.Testnet.Usdc.PaymentMethodId.ToString());
        Assert.Equal("EURC-STELLAR", StellarNetwork.Testnet.Eurc.PaymentMethodId.ToString());
    }

    [Theory]
    [InlineData("native", null, null, true, false)]
    [InlineData("credit_alphanum4", "USDC", UsdcIssuer, false, true)]
    [InlineData("credit_alphanum4", "USDC", OtherIssuer, false, false)] // same code, other issuer: not Circle USDC
    [InlineData("credit_alphanum4", "EURC", UsdcIssuer, false, false)]
    public void RecognisesTheAssetHorizonReports(string assetType, string? assetCode, string? assetIssuer, bool isXlm, bool isUsdc)
    {
        Assert.Equal(isXlm, StellarNetwork.Testnet.Xlm.Matches(assetType, assetCode, assetIssuer));
        Assert.Equal(isUsdc, StellarNetwork.Testnet.Usdc.Matches(assetType, assetCode, assetIssuer));
    }

    // The issuers are the ones on developers.circle.com/stablecoins/eurc-contract-addresses.
    [Theory]
    [InlineData("mainnet", "EURC", "GDHU6WRG4IEQXM5NZ4BMPKOXHW76MZM4Y2IEMFDVXBSDP6SJY4ITNPP2", true)]
    [InlineData("testnet", "EURC", "GB3Q6QDZYTHWT7E5PVS3W7FUT5GVAFC5KSZFFLPU25GO7VTC3NM2ZTVO", true)]
    [InlineData("mainnet", "EURC", "GB3Q6QDZYTHWT7E5PVS3W7FUT5GVAFC5KSZFFLPU25GO7VTC3NM2ZTVO", false)] // testnet EURC on mainnet
    [InlineData("testnet", "EURC", "GDHU6WRG4IEQXM5NZ4BMPKOXHW76MZM4Y2IEMFDVXBSDP6SJY4ITNPP2", false)]
    [InlineData("mainnet", "EURC", OtherIssuer, false)]
    [InlineData("testnet", "EURC", OtherIssuer, false)]
    [InlineData("mainnet", "USDC", "GDHU6WRG4IEQXM5NZ4BMPKOXHW76MZM4Y2IEMFDVXBSDP6SJY4ITNPP2", false)]
    public void OnlyCirclesEurcOnTheSameNetworkIsEurc(string network, string code, string issuer, bool expected)
    {
        var eurc = (network == "mainnet" ? StellarNetwork.Mainnet : StellarNetwork.Testnet).Eurc;
        Assert.Equal(expected, eurc.Matches("credit_alphanum4", code, issuer));
        Assert.False(eurc.Matches("native", null, null));
    }

    [Fact]
    public void PaidWithLabel()
    {
        Assert.Equal("XLM", StellarListener.AssetLabel("native", null));
        Assert.Equal("USDC", StellarListener.AssetLabel("credit_alphanum4", "USDC"));
    }
}

public class PaymentLinkTests
{
    private const string Destination = "GB2PI5GVFAWUYQ3MEWO5N5LVSRBFNN3XLM5QU6AMNJ37T6RW74GBSI2U";

    [Fact]
    public void XlmLink()
    {
        Assert.Equal(
            $"web+stellar:pay?destination={Destination}&amount=10&memo=519431945115436934&memo_type=MEMO_TEXT&network_passphrase=Test%20SDF%20Network%20%3B%20September%202015",
            StellarPaymentLinkExtension.BuildLink(StellarNetwork.Testnet, StellarNetwork.Testnet.Xlm, Destination, 10m, "519431945115436934"));
    }

    [Fact]
    public void UsdcLinkNamesTheAsset()
    {
        Assert.Equal(
            $"web+stellar:pay?destination={Destination}&amount=1&asset_code=USDC&asset_issuer=GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5&memo=10493967583385401184&memo_type=MEMO_TEXT&network_passphrase=Test%20SDF%20Network%20%3B%20September%202015",
            StellarPaymentLinkExtension.BuildLink(StellarNetwork.Testnet, StellarNetwork.Testnet.Usdc, Destination, 1.0000000m, "10493967583385401184"));
    }

    [Fact]
    public void EurcLinkNamesCirclesAssetOnEachNetwork()
    {
        Assert.Equal(
            $"web+stellar:pay?destination={Destination}&amount=10&asset_code=EURC&asset_issuer=GB3Q6QDZYTHWT7E5PVS3W7FUT5GVAFC5KSZFFLPU25GO7VTC3NM2ZTVO&memo=10493967583385401184&memo_type=MEMO_TEXT&network_passphrase=Test%20SDF%20Network%20%3B%20September%202015",
            StellarPaymentLinkExtension.BuildLink(StellarNetwork.Testnet, StellarNetwork.Testnet.Eurc, Destination, 10m, "10493967583385401184"));
        Assert.Equal(
            $"web+stellar:pay?destination={Destination}&amount=10&asset_code=EURC&asset_issuer=GDHU6WRG4IEQXM5NZ4BMPKOXHW76MZM4Y2IEMFDVXBSDP6SJY4ITNPP2&memo=10493967583385401184&memo_type=MEMO_TEXT",
            StellarPaymentLinkExtension.BuildLink(StellarNetwork.Mainnet, StellarNetwork.Mainnet.Eurc, Destination, 10m, "10493967583385401184"));
    }

    // SEP-0007 asks for the passphrase of every network except the public one.
    [Fact]
    public void MainnetLinkNamesNoNetwork()
    {
        Assert.Equal(
            $"web+stellar:pay?destination={Destination}&amount=10&memo=519431945115436934&memo_type=MEMO_TEXT",
            StellarPaymentLinkExtension.BuildLink(StellarNetwork.Mainnet, StellarNetwork.Mainnet.Xlm, Destination, 10m, "519431945115436934"));
    }

    [Theory]
    [InlineData(InvoiceType.TopUp, 0, "")]
    [InlineData(InvoiceType.Standard, 12, "&amount=12")]
    public void AnInvoiceWithoutAFixedAmountGetsALinkWithoutAnAmount(InvoiceType type, int price, string amount)
    {
        var network = StellarNetwork.Mainnet;
        var invoice = new BTCPayServer.Services.Invoices.InvoiceEntity { Type = type, Currency = "XLM", Price = price };
        var prompt = new BTCPayServer.Services.Invoices.PaymentPrompt
        {
            ParentEntity = invoice, PaymentMethodId = network.Xlm.PaymentMethodId, Currency = "XLM", Divisibility = 7, Destination = Destination
        };
        invoice.UpdateTotals();
        Assert.Equal($"web+stellar:pay?destination={Destination}{amount}",
            new StellarPaymentLinkExtension(network, network.Xlm).GetPaymentLink(prompt, null!));
    }

    [Fact]
    public void AmountUsesADotAndAtMostSevenDecimals()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("nl-BE");
            Assert.Equal(
                $"web+stellar:pay?destination={Destination}&amount=0.4516597",
                StellarPaymentLinkExtension.BuildLink(StellarNetwork.Mainnet, StellarNetwork.Mainnet.Xlm, Destination, 0.45165974m, ""));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}

public class StellarNetworkTests
{
    [Fact]
    public void MainnetUsesCircleMainnetUsdcAndThePublicExplorer()
    {
        var mainnet = StellarNetwork.Mainnet;
        Assert.Equal("https://horizon.stellar.org", mainnet.HorizonUrl);
        Assert.Equal("https://stellar.expert/explorer/public/tx/{0}", mainnet.ExplorerTxUrl);
        Assert.Equal("Public Global Stellar Network ; September 2015", mainnet.Passphrase);
        Assert.Equal("Test SDF Network ; September 2015", StellarNetwork.Testnet.Passphrase);
        Assert.True(mainnet.Usdc.Matches("credit_alphanum4", "USDC", "GA5ZSEJYB37JRC5AVCIA5MOP4RHTM335X2KGX3IHOJAPP5RE34K4KZVN"));
        // Testnet USDC must never count as a payment on mainnet.
        Assert.False(mainnet.Usdc.Matches("credit_alphanum4", "USDC", "GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5"));
    }

    [Fact]
    public void SamePaymentMethodIdsOnBothNetworks()
    {
        Assert.Equal(StellarNetwork.Testnet.Usdc.PaymentMethodId, StellarNetwork.Mainnet.Usdc.PaymentMethodId);
        Assert.Equal(new[] { "XLM-STELLAR", "USDC-STELLAR", "EURC-STELLAR" }, StellarNetwork.Mainnet.Assets.Select(a => a.PaymentMethodId.ToString()));
    }
}

public class WalletPaymentTests
{
    private const string Store = "GB2PI5GVFAWUYQ3MEWO5N5LVSRBFNN3XLM5QU6AMNJ37T6RW74GBSI2U";
    private const string Customer = "GAE6LG7QARAL2RXXBBLC7EHGXMUR7A3GHJXKB7AKTQWRRPPGT3DIUKF3";
    private static readonly Asset Usdc = new AssetTypeCreditAlphaNum4("USDC", "GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5");

    private static Transaction BuildTransaction(string memo, params Operation[] operations)
    {
        var builder = new TransactionBuilder(new Account(Customer, 1L));
        foreach (var operation in operations)
            builder.AddOperation(operation);
        return builder.AddMemo(Memo.Text(memo)).Build();
    }

    [Fact]
    public void AcceptsThePaymentForTheInvoice()
    {
        var payment = new PaymentOperation(KeyPair.FromAccountId(Store), Usdc, "1");
        var pathPayment = new PathPaymentStrictReceiveOperation(new AssetTypeNative(), "5", KeyPair.FromAccountId(Store), Usdc, "1", null);
        Assert.True(UIStellarWalletController.IsPaymentFor(BuildTransaction("123", payment), Store, Usdc, "123"));
        Assert.True(UIStellarWalletController.IsPaymentFor(BuildTransaction("123", pathPayment), Store, Usdc, "123"));
    }

    [Fact]
    public void RefusesAnyOtherTransaction()
    {
        var payment = new PaymentOperation(KeyPair.FromAccountId(Store), Usdc, "1");
        Assert.False(UIStellarWalletController.IsPaymentFor(BuildTransaction("999", payment), Store, Usdc, "123")); // other memo
        Assert.False(UIStellarWalletController.IsPaymentFor(BuildTransaction("123", payment), Customer, Usdc, "123")); // other address
        Assert.False(UIStellarWalletController.IsPaymentFor(BuildTransaction("123", payment), Store, new AssetTypeNative(), "123")); // other asset
        Assert.False(UIStellarWalletController.IsPaymentFor(BuildTransaction("123", payment, payment), Store, Usdc, "123")); // two operations
    }
}

public class ListenerTests
{
    [Theory]
    [InlineData("text", "123", "123", null)]
    [InlineData("id", "123", "123", null)]
    [InlineData("text", " 123 ", "123", null)]
    [InlineData("none", null, null, "no memo")]
    [InlineData("text", "", null, "no memo")]
    [InlineData("hash", "abc", null, "memo type hash")]
    public void ReadsTextAndIdMemosAndExplainsTheRest(string memoType, string? memoValue, string? memo, string? problem)
    {
        var result = StellarListener.ReadMemo(memoType, memoValue);
        Assert.Equal(memo, result.Memo);
        Assert.Equal(problem, result.Problem);
    }

    [Fact]
    public void OnlyAPaymentThatIsOnTheInvoiceCountsAsRecorded()
    {
        var xlm = StellarNetwork.Testnet.Xlm.PaymentMethodId;
        var usdc = StellarNetwork.Testnet.Usdc.PaymentMethodId;
#pragma warning disable CS0618 // Payments is the only way to fill an invoice without a database
        var invoice = new BTCPayServer.Services.Invoices.InvoiceEntity
        {
            Payments = [new BTCPayServer.Services.Invoices.PaymentEntity { Id = "1", PaymentMethodId = xlm }]
        };
#pragma warning restore CS0618
        Assert.True(StellarListener.IsRecorded(invoice, xlm, "1"));
        Assert.False(StellarListener.IsRecorded(invoice, xlm, "2"));
        Assert.False(StellarListener.IsRecorded(invoice, usdc, "1"));
        Assert.False(StellarListener.IsRecorded(new BTCPayServer.Services.Invoices.InvoiceEntity(), xlm, "1"));
    }
}

public class ListenerPacingTests
{
    // Stores, addresses with an open invoice per store, addresses without an open invoice.
    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(3, 1, 40)]
    [InlineData(50, 1, 200)]
    [InlineData(0, 0, 500)]
    [InlineData(2, 60, 20)]
    public void StaysUnderTheRateLimitAndReadsEveryAddress(int storeCount, int openCount, int otherCount)
    {
        var stores = Enumerable.Range(0, storeCount).Select(s => Enumerable.Range(0, openCount).Select(i => $"open{s}-{i}").ToHashSet()).ToList();
        var known = stores.SelectMany(s => s).Concat(Enumerable.Range(0, otherCount).Select(i => $"other{i}")).ToList();
        var lastRead = new Dictionary<string, long>();
        long reads = 0;
        var seconds = 0.0;
        for (var round = 0; round <= Math.Max(otherCount, openCount / 3); round++)
        {
            var addresses = StellarListener.AddressesToRead(stores, known, lastRead);
            Assert.All(stores, s => Assert.Equal(Math.Min(openCount, 3), addresses.Count(s.Contains)));
            foreach (var address in addresses)
                lastRead[address] = ++reads;
            seconds += StellarListener.PauseAfter(addresses.Count).TotalSeconds;
        }
        Assert.Equal(known.Count, lastRead.Count);
        Assert.True(reads <= seconds * 2400 / 3600 + 0.001);
    }

    [Theory]
    [InlineData("27368742790914049", 6372316, false)] // a real payment in ledger 6372282
    [InlineData("27368742790914049", 6372000, false)] // a Horizon server that is a little behind
    [InlineData("27368742790914049", 5000, true)] // the same cursor after a testnet reset
    [InlineData("0", 5000, false)]
    public void RecognizesACursorFromBeforeATestnetReset(string cursor, long latestLedger, bool expected) =>
        Assert.Equal(expected, StellarListener.IsFromBeforeReset(cursor, latestLedger));

    [Fact]
    public void WaitsAsLongAsHorizonAsksUpToTwoMinutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(42), StellarListener.PauseWhenLimited(TimeSpan.FromSeconds(42)));
        Assert.Equal(TimeSpan.FromMinutes(1), StellarListener.PauseWhenLimited(null));
        Assert.Equal(TimeSpan.FromMinutes(2), StellarListener.PauseWhenLimited(TimeSpan.FromMinutes(2)));
        Assert.Equal(TimeSpan.FromMinutes(2), StellarListener.PauseWhenLimited(TimeSpan.FromHours(1)));
    }
}
