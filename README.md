# Tillstone

[![Build and test](https://github.com/3emshh/tillstone/actions/workflows/build.yml/badge.svg)](https://github.com/3emshh/tillstone/actions/workflows/build.yml)

Tillstone is a plugin for [BTCPay Server](https://btcpayserver.org), the self-hosted payment server. It lets a store accept XLM, USDC and EURC on the Stellar network, straight into its own Stellar account. A customer who only has XLM can pay a USDC invoice: Stellar converts it in the same payment, and the store receives the exact USDC amount. Tillstone never asks for a secret key and never holds funds.

> **Status:** hackathon build for Stellar Hacks: Full Orbit (December 2026). Real payments have only been tested on Stellar **testnet**. On a BTCPay Server that runs on mainnet, Tillstone uses Stellar mainnet and real money, but it has not had a security review yet. Do not use it with real money yet.

<p>
  <img src="docs/images/checkout.png" width="200" alt="Checkout of an invoice of 1 USDC with a choice of XLM, EURC or USDC, a QR code, and the address, memo and amount, each with a copy button">
  <img src="docs/images/payments-without-an-invoice.png" width="300" alt="Page with two Stellar payments that are on no invoice, each with the reason and a button to link it to an invoice">
  <img src="docs/images/refund.png" width="300" alt="Refund page with the customer's address and the amount filled in, and a button to continue with the Varial wallet">
</p>

## Try it

### In your browser, without installing anything

[![Open in GitHub Codespaces](https://github.com/codespaces/badge.svg)](https://codespaces.new/3emshh/tillstone?quickstart=1)

You need a GitHub account, and this uses the Codespaces hours of that account.

1. Open the codespace with the button above. Click "Trust Folder & Continue" if VS Code asks for it.
2. The terminal then shows the login, two checkout links and the commands that pay them. If nothing happens, run `bash demo/codespace.sh`.
3. Open a checkout link and run its command. The checkout changes to paid a few seconds later.
4. Stop the codespace at https://github.com/codespaces when you are done.

### On your own computer, with Docker

You need git and Docker with Docker Compose. The ready-made images are for x86-64 processors.

```sh
git clone https://github.com/3emshh/tillstone.git
cd tillstone
docker compose -f demo/docker-compose.yml up -d
docker compose -f demo/docker-compose.yml run --rm testpayer setup
```

BTCPay Server needs some time after it starts. `setup` waits for it, and then creates a login, a store, two funded testnet accounts and two invoices of 1 USD. It prints the login, a checkout link for each invoice and the command that pays it.

Open a link and run its command. The checkout changes to paid a few seconds later. The first invoice is paid in XLM. The second one asks for USDC and is paid by a customer who only has XLM.

- **Port 14142 is taken:** `up` then says "port is already allocated". Replace 14142 with a free port in both places in [demo/docker-compose.yml](demo/docker-compose.yml) and run the last two commands again.
- **"To start accepting payments, set up a wallet or a Lightning node":** the BTCPay dashboard can say this while Stellar already works. You can ignore it.
- **Another processor, or your own build:** see [Build the images yourself](docs/manual-setup.md#build-the-images-yourself).
- **No `setup`:** see [Set it up by hand](docs/manual-setup.md).

## Try the rest

Log in at http://localhost:14142 with the login that `setup` printed. Run `setup` again when you need two new invoices. In a codespace, log in at the address that the terminal shows after "The demo is ready", and run `bash demo/codespace.sh` for new invoices.

**Link a payment without a memo.** Open the checkout of an unpaid invoice, choose XLM, and send that amount without the memo. The `" "` stands for no memo.

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer pay customer <address> <amount> " "
```

The payment appears under Wallets > Payments without an invoice. Click "Link to an invoice", choose the invoice and confirm. BTCPay then marks the invoice as settled.

**Open the refund page.** Open a paid invoice under Invoices and click "Refund" in the table "Stellar payments". You can look at the page without a wallet, but you need the [Varial browser wallet](docs/manual-setup.md#pay-with-the-varial-browser-wallet), with the store's account in it, to finish a refund.

**Turn on EURC.** The store's account needs a trustline first:

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer trust merchant EURC
```

Then turn on "Accept EURC (Circle)" under Wallets > Stellar and save. New invoices offer EURC on the checkout. To pay one you need test EURC, see [Pay an invoice in EURC](docs/manual-setup.md#pay-an-invoice-in-eurc).

**Change the language.** Open Translations in the menu at the top right, install Dutch or French and select it. The Stellar screens and the checkout follow.

**Stop.** Your data stays in Docker volumes. `up -d` starts the demo again, and you then log in again. To delete the data too, see [Stop](docs/manual-setup.md#stop).

```sh
docker compose -f demo/docker-compose.yml down
```

XLM looks oddly priced on testnet because BTCPay uses the real market rate from Kraken, while the testnet exchange has its own prices for test tokens.

## What it does

- Adds XLM, USDC and EURC on Stellar as payment methods to BTCPay Server 2.5.1. USDC and EURC only count when Circle issued them.
- Matches each payment to its invoice by memo and asset. The invoice is marked paid a few seconds later on a small server.
- Shows a checkout with a QR code (SEP-0007), and the address, memo and amount to copy.
- Lets a customer pay a USDC invoice with XLM. The store still receives the exact USDC amount.
- Lets a customer pay with one button through the Varial browser wallet (formerly Freighter).
- Lets the merchant refund a payment in full or in part, signed in the merchant's own wallet.
- Shows payments that match no invoice, with the reason, and lets the merchant link them by hand.
- Refuses anything that looks like a secret key on the settings screen, and checks the account and its trustlines there.
- Works in English, Dutch and French.

[How it works](docs/how-it-works.md) has the details.

## Proof on testnet

- [An XLM invoice paid with the Varial button](https://stellar.expert/explorer/testnet/tx/d82c9e870d21b0b79b1d7dbcc016f0286ce6bce194784f2f7cd844b851bf58dd) (8.9907927 XLM)
- [A USDC invoice paid with the Varial button from a wallet without USDC](https://stellar.expert/explorer/testnet/tx/ac40f63f625f30e42164b49c9796f6f1309892d0ac0630f232fc5386171d0e46): the customer sent 0.4601507 XLM, the store received 1 USDC
- [A payment without a memo, linked to its invoice by hand](https://stellar.expert/explorer/testnet/tx/d60818f9a2530d333e6518ed933d0e8de773c847ae11e5a90bec0eaa34d61b40) (9.022037 XLM)
- [A refund to a customer without a USDC trustline](https://stellar.expert/explorer/testnet/tx/951ed5af327372e842b9b538f8f70cbb0363c8ef4a52f2fc16b5c250b1004a41): 1 USDC left the store's wallet, the customer received 9.0472822 XLM. A test script signed it, not the Varial extension.
- [An invoice of 5 EUR paid with exactly 5 EURC](https://stellar.expert/explorer/testnet/tx/e973d3374cfb8376f61ca998e99385ec4c95ee3578ce97e105ddbfab75768ebf), also signed by a test script

The [evidence log](docs/evidence/LOG.md) has the other transactions, with what was measured and what was not.

## Limits

- There has been no security review and no real payment on mainnet.
- A refund and a EURC payment with the real Varial extension have not been tested, and neither has scanning the QR code with a mobile wallet.
- A payment made by a contract is not recorded automatically. The merchant has to link it by hand, and a link cannot be undone.
- Tillstone uses the public Horizon servers. With more than about 100 stores that have an open invoice at the same moment, payments can take minutes to show up.

The full list is in [Not done yet](docs/how-it-works.md#not-done-yet).

## More

- [Set it up by hand](docs/manual-setup.md): accounts, XLM, USDC, EURC and the Varial wallet
- [How it works](docs/how-it-works.md): the design, the limits and the rate rules
- [Security](SECURITY.md): how to report a problem
- [Evidence log](docs/evidence/LOG.md): what was built and measured

## Development

You need the .NET 10 SDK and the BTCPay Server submodule.

```sh
git submodule update --init --recursive
dotnet build src/Tillstone/Tillstone.csproj -c Debug
dotnet test --project tests/Tillstone.Tests/Tillstone.Tests.csproj
```

Tests that need a database are skipped unless `TESTS_POSTGRES` is set, see [Tests and builds](docs/how-it-works.md#tests-and-builds).

## License

MIT, see [LICENSE](LICENSE). Tillstone uses [stellar-dotnet-sdk](https://github.com/Beans-BV/dotnet-stellar-sdk) (Apache-2.0) and is built on [BTCPay Server](https://github.com/btcpayserver/btcpayserver) (MIT).

This is independent software, not affiliated with, sponsored or endorsed by the Stellar Development Foundation.
