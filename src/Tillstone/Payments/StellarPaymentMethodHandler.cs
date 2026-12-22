using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using BTCPayServer;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Tillstone.Payments;

public class StellarPaymentMethodHandler(StellarAsset asset, ILogger<StellarPaymentMethodHandler> logger) : IPaymentMethodHandler
{
    public JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;

    public PaymentMethodId PaymentMethodId { get; } = asset.PaymentMethodId;

    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = asset.Code;
        context.Prompt.Divisibility = asset.Divisibility;
        context.Prompt.RateDivisibility = null;
        return Task.CompletedTask;
    }

    public Task ConfigurePrompt(PaymentMethodContext context)
    {
        var config = ParseConfig(context.PaymentMethodConfig);
        if (!StellarDotnetSdk.StrKey.IsValidEd25519PublicKey(config.Address))
            throw new PaymentMethodUnavailableException("No valid Stellar address is configured for this store");

        var memo = MemoForInvoice(context.InvoiceEntity.Id);
        context.Prompt.Destination = config.Address;
        context.Prompt.PaymentMethodFee = 0;
        context.Prompt.Details = JObject.FromObject(new StellarPromptDetails { Memo = memo }, Serializer);
        // Track the memo, never the shared store address: BTCPay disables a payment
        // method on a new invoice when another invoice already tracks the same destination.
        context.TrackedDestinations.Add(memo);
        return Task.CompletedTask;
    }

    public Task ValidatePaymentMethodConfig(PaymentMethodConfigValidationContext validationContext)
    {
        var config = ParseConfig(validationContext.Config);
        config.Address = (config.Address ?? "").Trim();
        // Only BTCPay's API shows this error, and that answers in English. The settings screen checks the address itself.
        var error = StellarAddress.Validate(config.Address, NullStringLocalizer.Instance);
        if (error != null)
            validationContext.ModelState.AddModelError(nameof(config.Address), error);
        else
            LogNewAddress(validationContext, config.Address);
        validationContext.Config = JToken.FromObject(config, Serializer);
        return Task.CompletedTask;
    }

    // BTCPay's API saves the address itself after this, and does not tell the plugin whether that worked. So the line says asked.
    private void LogNewAddress(PaymentMethodConfigValidationContext context, string address)
    {
        var before = (context.PreviousConfig as JObject)?.ToObject<StellarPaymentMethodConfig>(Serializer)?.Address;
        if (before != address)
            logger.LogWarning("Tillstone: user {UserId} asked through BTCPay's API to change the {Currency} address of store {StoreId} from {OldAddress} to {NewAddress}",
                context.User.GetId(), asset.Code, context.Store?.Id, string.IsNullOrEmpty(before) ? "none" : before, address);
    }

    object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config) => ParseConfig(config);

    object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details) =>
        details.ToObject<StellarPromptDetails>(Serializer) ?? throw new FormatException($"Invalid {nameof(StellarPromptDetails)}");

    object IPaymentMethodHandler.ParsePaymentDetails(JToken details) =>
        details.ToObject<StellarPaymentData>(Serializer) ?? throw new FormatException($"Invalid {nameof(StellarPaymentData)}");

    private StellarPaymentMethodConfig ParseConfig(JToken config) =>
        config.ToObject<StellarPaymentMethodConfig>(Serializer) ?? throw new FormatException($"Invalid {nameof(StellarPaymentMethodConfig)}");

    // One memo per invoice, the same for every Stellar asset, so a customer who copies the memo
    // shown for one asset and pays with another asset is still matched to the right invoice.
    internal static string MemoForInvoice(string invoiceId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("tillstone-memo:" + invoiceId));
        var value = BitConverter.ToUInt64(hash, 0);
        if (value == 0)
            value = 1;
        return value.ToString(CultureInfo.InvariantCulture);
    }
}
