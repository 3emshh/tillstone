using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Fills a new BTCPay Server through its public API: an admin account, a store that accepts Stellar
// payments, and invoices to pay. For the local testnet demo only.
class DemoStore(string btcpayUrl, string statePath)
{
    private const string Email = "demo@tillstone.local";
    private readonly HttpClient http = new() { BaseAddress = new Uri(btcpayUrl) };

    public record Login(string Email, string Password);

    // What a wallet reads from the QR code (a SEP-0007 link).
    public record PaymentRequest(string Destination, string Amount, string Memo);

    private class State
    {
        public string Password { get; set; } = "";
        public string ApiKey { get; set; } = "";
        public string StoreId { get; set; } = "";
    }

    public async Task WaitUntilReady()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await http.GetAsync("api/v1/health");
                if (response.IsSuccessStatusCode)
                    return;
            }
            catch (HttpRequestException) when (attempt < 60)
            {
                // Not listening yet.
            }
            if (attempt >= 60)
                throw new InvalidOperationException("BTCPay Server did not start within 2 minutes.");
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }

    // Safe to run again: it reuses the account and the store from the first run.
    public async Task<Login> Prepare(string storeAddress)
    {
        var state = LoadState();
        if (state.Password.Length == 0)
        {
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant();
            await Send(HttpMethod.Post, "api/v1/users", new { email = Email, password, isAdministrator = true, sendInvitationEmail = false }, null,
                "This BTCPay Server already has an admin account that this command did not create. Follow the steps in docs/manual-setup.md instead.");
            state.Password = password;
            SaveState(state);
        }
        if (state.ApiKey.Length == 0)
        {
            var basic = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Email}:{state.Password}")));
            var key = await Send(HttpMethod.Post, "api/v1/api-keys",
                new { label = "Tillstone demo", permissions = new[] { "btcpay.store.canmodifystoresettings" } }, basic);
            state.ApiKey = key!["apiKey"]!.GetValue<string>();
            SaveState(state);
        }
        var token = Token(state);
        if (state.StoreId.Length == 0)
        {
            var store = await Send(HttpMethod.Post, "api/v1/stores", new { name = "Tillstone demo", defaultCurrency = "USD" }, token);
            state.StoreId = store!["id"]!.GetValue<string>();
            SaveState(state);
        }
        foreach (var method in new[] { "XLM-STELLAR", "USDC-STELLAR" })
            await Send(HttpMethod.Put, $"api/v1/stores/{state.StoreId}/payment-methods/{method}",
                new { enabled = true, config = new { address = storeAddress } }, token);
        return new Login(Email, state.Password);
    }

    public async Task<string> CreateInvoice(decimal amount, string currency, string paymentMethodId)
    {
        var state = LoadState();
        var invoice = await Send(HttpMethod.Post, $"api/v1/stores/{state.StoreId}/invoices",
            new { amount, currency, checkout = new { defaultPaymentMethod = paymentMethodId, expirationMinutes = 60 } }, Token(state));
        return invoice!["id"]!.GetValue<string>();
    }

    public async Task<PaymentRequest> GetPaymentRequest(string invoiceId, string paymentMethodId)
    {
        var methods = await Send(HttpMethod.Get, $"api/v1/invoices/{invoiceId}/payment-methods", null, Token(LoadState()));
        var method = methods!.AsArray().FirstOrDefault(m => m!["paymentMethodId"]!.GetValue<string>() == paymentMethodId)
            ?? throw new InvalidOperationException($"Invoice {invoiceId} cannot be paid with {paymentMethodId}.");
        var link = method["paymentLink"]!.GetValue<string>();
        var values = link[(link.IndexOf('?') + 1)..].Split('&')
            .Select(part => part.Split('=', 2))
            .ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[^1]));
        return new PaymentRequest(values["destination"], values["amount"], values["memo"]);
    }

    public async Task<string> GetInvoiceStatus(string invoiceId)
    {
        var invoice = await Send(HttpMethod.Get, $"api/v1/invoices/{invoiceId}", null, Token(LoadState()));
        return invoice!["status"]!.GetValue<string>();
    }

    private static AuthenticationHeaderValue Token(State state) => state.ApiKey.Length > 0
        ? new AuthenticationHeaderValue("token", state.ApiKey)
        : throw new InvalidOperationException("Run setup first.");

    private async Task<JsonNode?> Send(HttpMethod method, string path, object? body, AuthenticationHeaderValue? authorization, string? unauthorized = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = authorization;
        if (body != null)
            request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && unauthorized != null)
            throw new InvalidOperationException(unauthorized);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"BTCPay Server answered {(int)response.StatusCode} to {method} {path}: {text}");
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    private State LoadState() =>
        File.Exists(statePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(statePath)) ?? new State() : new State();

    private void SaveState(State state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        File.WriteAllText(statePath, JsonSerializer.Serialize(state));
    }
}
