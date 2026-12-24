# AGENTS.md

Tillstone is a plugin for BTCPay Server that lets a store accept XLM, USDC and EURC on the Stellar network, straight into its own Stellar account. It runs on Stellar testnet, unless BTCPay Server itself runs on mainnet.

## Run the demo

You need git and Docker with Docker Compose.

```sh
git clone https://github.com/3emshh/tillstone.git
cd tillstone
docker compose -f demo/docker-compose.yml run --rm testpayer setup
```

The last command downloads the images if you do not have them yet, starts BTCPay Server on http://localhost:14142 and prints "The demo is ready", a login, two checkout links and the commands that pay them. If Friendbot or Horizon refuses a request, run the same command again.

Pay both invoices with the ids from that output:

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer pay-invoice <id>
docker compose -f demo/docker-compose.yml run --rm testpayer pay-invoice <id> USDC
```

The last line of each should be "Invoice <id> is settled."

`docker compose -f demo/docker-compose.yml down` stops the demo and keeps its data.

## Build and test

You need the .NET 10 SDK and the BTCPay Server submodule.

```sh
git submodule update --init --recursive
dotnet build src/Tillstone/Tillstone.csproj -c Debug
dotnet test --project tests/Tillstone.Tests/Tillstone.Tests.csproj
```

Tests that need a database are skipped unless `TESTS_POSTGRES` is set. [Tests and builds](docs/how-it-works.md#tests-and-builds) shows how to run those too.

## Where things are

- `src/Tillstone/Payments`: the payment methods, the networks and what is stored with a payment
- `src/Tillstone/Services`: the listener, recording payments, linking by hand, refunds and the Horizon client
- `src/Tillstone/Controllers`: the settings, payments and refund pages, and the endpoints behind the wallet button
- `src/Tillstone/Plugins/Tillstone/Views`: the pages and the checkout
- `tests/Tillstone.Tests`: the tests
- `tools/Tillstone.TestPayer`: the testnet helper that fills the demo and pays invoices
- `demo`: the Compose file and the images of the demo

## Rules for changes

- Never ask for, store or log a secret key.
- Use only testnet in tests.
- Do not change `submodules/btcpayserver`.
- Change a text on a screen in `src/Tillstone/EnglishTexts.cs`, `src/Tillstone/Translations/nl.json` and `src/Tillstone/Translations/fr.json` together.

What is not finished is in [Not done yet](docs/how-it-works.md#not-done-yet).
