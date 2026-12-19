using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Tillstone.Payments;

public class StellarPaymentMethodHandler(StellarAsset asset) : IPaymentMethodHandler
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

        var memo = NewMemo();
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
        if (config.Address.StartsWith("S", StringComparison.Ordinal))
            validationContext.ModelState.AddModelError(nameof(config.Address),
                "This looks like a secret key. Never paste a secret key here. Enter your public Stellar address (starts with G).");
        else if (!StellarDotnetSdk.StrKey.IsValidEd25519PublicKey(config.Address))
            validationContext.ModelState.AddModelError(nameof(config.Address),
                "Enter a valid public Stellar address (starts with G).");
        validationContext.Config = JToken.FromObject(config, Serializer);
        return Task.CompletedTask;
    }

    object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config) => ParseConfig(config);

    object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details) =>
        details.ToObject<StellarPromptDetails>(Serializer) ?? throw new FormatException($"Invalid {nameof(StellarPromptDetails)}");

    object IPaymentMethodHandler.ParsePaymentDetails(JToken details) =>
        details.ToObject<StellarPaymentData>(Serializer) ?? throw new FormatException($"Invalid {nameof(StellarPaymentData)}");

    private StellarPaymentMethodConfig ParseConfig(JToken config) =>
        config.ToObject<StellarPaymentMethodConfig>(Serializer) ?? throw new FormatException($"Invalid {nameof(StellarPaymentMethodConfig)}");

    internal static string NewMemo()
    {
        ulong value;
        do
        {
            value = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8), 0);
        } while (value == 0);
        return value.ToString(CultureInfo.InvariantCulture);
    }
}
