using System.Globalization;
using Tillstone.Payments;
using Tillstone.Services;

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
        Assert.Equal("XLM-STELLAR", StellarAsset.Xlm.PaymentMethodId.ToString());
        Assert.Equal("USDC-STELLAR", StellarAsset.Usdc.PaymentMethodId.ToString());
    }

    [Theory]
    [InlineData("native", null, null, true, false)]
    [InlineData("credit_alphanum4", "USDC", UsdcIssuer, false, true)]
    [InlineData("credit_alphanum4", "USDC", OtherIssuer, false, false)] // same code, other issuer: not Circle USDC
    [InlineData("credit_alphanum4", "EURC", UsdcIssuer, false, false)]
    public void RecognisesTheAssetHorizonReports(string assetType, string? assetCode, string? assetIssuer, bool isXlm, bool isUsdc)
    {
        Assert.Equal(isXlm, StellarAsset.Xlm.Matches(assetType, assetCode, assetIssuer));
        Assert.Equal(isUsdc, StellarAsset.Usdc.Matches(assetType, assetCode, assetIssuer));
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
            $"web+stellar:pay?destination={Destination}&amount=10&memo=519431945115436934&memo_type=MEMO_TEXT",
            StellarPaymentLinkExtension.BuildLink(StellarAsset.Xlm, Destination, 10m, "519431945115436934"));
    }

    [Fact]
    public void UsdcLinkNamesTheAsset()
    {
        Assert.Equal(
            $"web+stellar:pay?destination={Destination}&amount=1&asset_code=USDC&asset_issuer=GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5&memo=10493967583385401184&memo_type=MEMO_TEXT",
            StellarPaymentLinkExtension.BuildLink(StellarAsset.Usdc, Destination, 1.0000000m, "10493967583385401184"));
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
                StellarPaymentLinkExtension.BuildLink(StellarAsset.Xlm, Destination, 0.45165974m, ""));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
