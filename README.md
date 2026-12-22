# Tillstone

[![Build and test](https://github.com/3emshh/tillstone/actions/workflows/build.yml/badge.svg)](https://github.com/3emshh/tillstone/actions/workflows/build.yml)

Tillstone is a plugin for [BTCPay Server](https://btcpayserver.org) that lets a store accept payments on the Stellar network, in XLM, USDC and EURC. Payments go straight to the store's own Stellar account. Tillstone never asks for a secret key and never holds funds.

> **Status:** hackathon build for Stellar Hacks: Full Orbit (December 2026). Real payments have only been tested on Stellar **testnet**. On a BTCPay Server that runs on mainnet, Tillstone uses Stellar mainnet and real money, but it has not had a security review yet. Do not use it with real money yet.

## What it does

- Adds three payment methods to BTCPay Server 2.5.1: `XLM-STELLAR`, `USDC-STELLAR` and `EURC-STELLAR`. USDC and EURC only count when they are issued by Circle.
- 1 EURC counts as 1 EUR, so an invoice of 10 EUR asks for exactly 10 EURC. EURC is off until the merchant turns it on.
- It follows BTCPay Server's own network: Stellar mainnet when BTCPay runs on mainnet (Horizon at `horizon.stellar.org`, Circle USDC issuer `GA5ZSEJYB37JRC5AVCIA5MOP4RHTM335X2KGX3IHOJAPP5RE34K4KZVN`, Circle EURC issuer `GDHU6WRG4IEQXM5NZ4BMPKOXHW76MZM4Y2IEMFDVXBSDP6SJY4ITNPP2`), Stellar testnet for every other BTCPay network. The demo runs BTCPay on regtest, so it uses testnet.
- A store uses one Stellar address for all its invoices. Each invoice gets its own memo, derived from the invoice id and the same for every asset, so payments can be told apart.
- The checkout shows a QR code with a SEP-0007 payment link, plus the address, the memo and the amount, each with a copy button that also works from the keyboard.
- A background listener polls Horizon (every 5 seconds on a small server), matches each payment to its invoice by memo and asset, and records it in BTCPay. Stellar payments are final once they are in a ledger, so the invoice is marked paid right away. Partial and late payments are handled by BTCPay as usual. BTCPay uses the moment Tillstone records a payment, not its time on Stellar, so a payment sent just before the invoice expires and read just after it counts as paid late.
- Customers can also pay with another asset through a Stellar path payment: they send, for example, XLM, and the store receives the exact USDC amount. Tillstone records the USDC and notes what the customer sent. This needs a route on Stellar from XLM to the asset of the invoice. On 22 December 2026 there was one for EURC on mainnet, but not on testnet.
- Customers with the Varial browser wallet (formerly Freighter) can pay with one button and approve the payment in the wallet. Tillstone builds the transaction on the server, as a path payment from XLM when the customer does not hold enough of the USDC or EURC that the invoice asks for. The wallet signs it in the browser, and Tillstone sends it to Stellar only if it is one payment in the right asset, to the store's address and with this invoice's memo. The amount is not checked there: BTCPay counts a smaller payment as a partial payment. Tillstone never sees a secret key.
- The invoice page in BTCPay lists each Stellar payment with the sender, a link to the transaction on StellarExpert, and what the customer paid with.
- Merchants can refund a payment in full or in part from the invoice page and sign the refund themselves with Varial. If the customer has no trustline for the USDC or EURC, the customer can get XLM instead, as long as Stellar can convert it. BTCPay's own "Issue Refund" button does not send a Stellar refund, and the invoice stays settled after a refund.
- An XLM, USDC or EURC payment that reaches the store address but matches no invoice is written to the server log as a warning. This covers plain payments and path payments. Other assets, account merges and payments made by a contract are skipped without a log line.
- Merchants can see the payments that are on no invoice under Wallets > Stellar > Payments without an invoice, with the reason, and link one to an invoice by hand. That also works for a payment made by a contract. The page suggests unpaid invoices that ask for exactly that amount, and shows the payment and the invoice next to each other before anything is linked. The invoice page marks the payment as "linked by hand".
- Merchants set it up in BTCPay under Wallets > Stellar: one address and a switch per asset. The screen checks that the account exists on the Stellar network in use and whether it has a trustline for USDC and for EURC, and it refuses anything that looks like a secret key. If the assets were given different addresses through BTCPay's API, the screen shows that and only replaces them after a confirmation.
- Tillstone works in English, Dutch and French and follows the language of BTCPay.

## How to run

You need git and Docker with Docker Compose.

```sh
git clone https://github.com/3emshh/tillstone.git
cd tillstone
docker compose -f demo/docker-compose.yml up -d
```

This downloads ready-made images that GitHub Actions built from this repository. They are for x86-64 processors. To build everything yourself, or on another processor, use these commands instead. The first build takes a few minutes:

```sh
git submodule update --init --recursive
docker compose -f demo/docker-compose.yml --profile tools build
docker compose -f demo/docker-compose.yml up -d
```

### See it work

One more command prepares everything:

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer setup
```

It waits for BTCPay Server and then creates a demo login, a store, two funded testnet accounts and two invoices. It prints the login, a checkout link for each invoice, and the command that pays it. Open a link, run its command, and the checkout changes to paid a few seconds later. The first invoice is paid in XLM. The second one asks for USDC and is paid by a customer who only has XLM.

You can also pay with a browser wallet, see [Pay with the Varial browser wallet](#pay-with-the-varial-browser-wallet).

If you downloaded the images before, get the latest ones first with `docker compose -f demo/docker-compose.yml --profile tools pull`.

### Set it up by hand

Skip this and the next five sections if you used `setup`. Open http://localhost:14142. The first account you register becomes the server admin. Create a store.

### Two testnet accounts

The repo has a small helper that creates funded testnet accounts with Friendbot and sends test payments. It runs in a container and keeps its testnet keys in a Docker volume, outside the repository.

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer new-account merchant
docker compose -f demo/docker-compose.yml run --rm testpayer new-account customer
```

Each command prints the account's public address (it starts with G).

### Pay an invoice in XLM

1. In BTCPay, open Wallets > Stellar, paste the merchant address, turn on "Accept XLM" and save.
2. Go to Invoices > Create Invoice and make an invoice, for example 1 USD. Open its checkout and note the XLM amount and the memo.
3. Pay it from the customer account:

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer pay customer <merchant address> <amount> <memo>
```

A few seconds later the checkout shows the invoice as paid.

### Pay an invoice in USDC

Both accounts need a USDC trustline, and the customer needs some test USDC.

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer trust merchant USDC
docker compose -f demo/docker-compose.yml run --rm testpayer trust customer USDC
```

Get test USDC for the customer address from Circle's faucet at https://faucet.circle.com (choose USDC and Stellar Testnet). Then turn on "Accept USDC" under Wallets > Stellar, pick USDC on the checkout of a new invoice, and pay:

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer pay customer <merchant address> <amount> <memo> USDC
```

### Pay an invoice in EURC

Both accounts need a EURC trustline, and the customer needs some test EURC.

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer trust merchant EURC
docker compose -f demo/docker-compose.yml run --rm testpayer trust customer EURC
```

Get test EURC for the customer address from Circle's faucet at https://faucet.circle.com (choose EURC and Stellar Testnet). Then turn on "Accept EURC" under Wallets > Stellar, pick EURC on the checkout of a new invoice, and pay:

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer pay customer <merchant address> <amount> <memo> EURC
```

### Pay a USDC invoice with XLM

The store still receives exactly the USDC amount; the Stellar DEX converts the customer's XLM on the way. The merchant needs the USDC trustline, the customer does not.

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer pay-path customer <merchant address> <usdc amount> <memo> USDC XLM 5
```

The last number is the most XLM the customer is willing to spend.

### Pay with the Varial browser wallet

This is the quickest way to pay, because the wallet fills in the address, the amount and the memo. It needs a store with a Stellar address, as set up above. It was tested in Chrome.

1. Install [Varial Wallet](https://chromewebstore.google.com/detail/bcacfldlkkdogcmkkibnjlakofdplcbk) (formerly Freighter), create a wallet and switch it to Test Net.
2. Fund the wallet with testnet XLM by opening `https://friendbot.stellar.org/?addr=<your wallet address>`.
3. Open the checkout of a new invoice and choose XLM, USDC or EURC. Click "Pay with Varial", then approve the connection and the payment in the wallet.

The button only shows when the extension is installed, so reload the checkout if it was already open. The wallet does not need any USDC: for a USDC invoice Tillstone then builds a payment that converts XLM on the way. For EURC that did not work on testnet on 22 December 2026, so there the wallet needs EURC itself.

Stop everything with `docker compose -f demo/docker-compose.yml down`.

## Proof on testnet

A few of the testnet transactions from development. The links open StellarExpert.

- [First XLM invoice paid](https://stellar.expert/explorer/testnet/tx/1a705c866af5b1c5d3de7e13c5061b65788748e33a7446919b1333585b2a0d61) (10 XLM)
- [First USDC invoice paid](https://stellar.expert/explorer/testnet/tx/8fbf52585bac93c6951cf3ef2762188aa1a4d5a3be987b807a739df64f67c017) (1 USDC)
- [A 5 XLM invoice paid in the Docker demo](https://stellar.expert/explorer/testnet/tx/819403e4a5129f30bc9ec87696609911597e06c1e5b3a5fb028d0a50da68741e), started from scratch
- [A 1 USD invoice paid in USDC by a customer who sent XLM](https://stellar.expert/explorer/testnet/tx/2219b69af02652800208d5bd5fc8a5e019d8e62fbe51ac1d374a893f081267f8) (path payment)
- [An XLM invoice paid with the Varial button](https://stellar.expert/explorer/testnet/tx/d82c9e870d21b0b79b1d7dbcc016f0286ce6bce194784f2f7cd844b851bf58dd) (8.9907927 XLM)
- [A USDC invoice paid with the Varial button from a wallet without USDC](https://stellar.expert/explorer/testnet/tx/ac40f63f625f30e42164b49c9796f6f1309892d0ac0630f232fc5386171d0e46): the customer sent 0.4601507 XLM, the store received 1 USDC
- [A 1 EUR invoice paid in USDC by a customer who sent XLM](https://stellar.expert/explorer/testnet/tx/a58631f7389e1881f0cc36aa6a46d4b73437dfacac410b872b46f1d8a5ec4146) (1.0693913 USDC)
- [A refund to a customer without a USDC trustline](https://stellar.expert/explorer/testnet/tx/951ed5af327372e842b9b538f8f70cbb0363c8ef4a52f2fc16b5c250b1004a41): 1 USDC left the store's wallet, the customer received 9.0472822 XLM. A test script signed it, not the Varial extension.
- [A payment without a memo, linked to its invoice by hand](https://stellar.expert/explorer/testnet/tx/d60818f9a2530d333e6518ed933d0e8de773c847ae11e5a90bec0eaa34d61b40) (9.022037 XLM), after which BTCPay marked the invoice as settled
- [An invoice of 5 EUR paid in EURC](https://stellar.expert/explorer/testnet/tx/e973d3374cfb8376f61ca998e99385ec4c95ee3578ce97e105ddbfab75768ebf): the store received exactly 5 EURC. A test script signed it, not the Varial extension.
- [A refund of 2 of those 5 EURC](https://stellar.expert/explorer/testnet/tx/ab02775fbe271e37d1c88b993491f4e7fc14593137dc48383d63b8cb9d127d0d), also signed by a test script

The full record, with what was measured and what was not, is in [docs/evidence/LOG.md](docs/evidence/LOG.md).

## How it plugs into BTCPay

- Each asset is a regular BTCPay payment method (`IPaymentMethodHandler`), registered like the Tether and Monero plugins do it.
- BTCPay tracks the memo for each invoice, not the shared store address. If two invoices tracked the same address, BTCPay would switch the payment method off for the second one.
- The listener keeps one Horizon cursor per store address, so it continues where it left off and keeps watching addresses after their invoices expire. If it reads a payment again after an error, BTCPay refuses the duplicate, and the listener asks BTCPay to update the invoice if it is still new or already expired.
- A new address is saved before the first request to Horizon, so it is not forgotten when Horizon is down. Its first read starts at a ledger that closed at least 5 minutes before its oldest open invoice, or at the oldest ledger Horizon still has.
- The listener reads each Horizon record on its own. A payment record it cannot read is logged once with its transaction hash and skipped, so the payments after it are still recorded.
- If one store address cannot be read (for example an account that is not funded yet), the listener logs a warning once and keeps handling every other address.
- Horizon allows 3600 requests per hour per IP address by default, so the listener stays at 2400 or less. Each round it reads at most 3 addresses with an open invoice per store, plus one older address for late payments. The address that waited longest goes first, so a store with more addresses has them read in turn and does not hold up other stores. An address that several stores use is read when it is the turn of any of them. An address with more than 200 new operations is read in pages, up to 5 per round. A round takes 5 seconds for up to three requests and gets longer after that, to about 75 seconds when 50 stores have an open invoice at the same time, each on its own address that needs one request. If Horizon answers 429, the listener waits as long as Horizon asks, up to 2 minutes.
- Stellar testnet is reset now and then. The listener checks for that once an hour and then reads each address from the start, because Horizon gives an empty page instead of an error for an old cursor.
- Each payment is stored with its Stellar operation id, so BTCPay refuses duplicates.
- The page with payments that are on no invoice stores nothing. It asks Horizon for the latest 200 payment records of the store address, and 200 older ones with each click on "Older", and leaves out what is in BTCPay's Payments table. Viewing needs the permission to view invoices, linking the permission to modify them. BTCPay hides its Wallets menu from users who may not view wallets, such as the Employee and Guest roles, so they need the link `/stores/<store id>/tillstone/stellar/payments`.
- When the merchant confirms a link, only the ids come from the browser. Tillstone reads the operation from Horizon again and checks that it succeeded, that the asset and issuer are right, that it arrived at the address in the invoice, that the invoice belongs to this store and is new or expired, and that the payment is on no invoice yet. It then records the amount Horizon reports with the same code as the listener. Two clicks at once, or the listener at the same moment, still record it once.
- A payment linked to an expired invoice becomes "Expired (paid late)" in BTCPay. The merchant can mark that invoice as settled on the invoice page.
- A payment made by a contract can be linked when the operation has exactly one transfer in that asset to the store. BTCPay keeps one payment per operation and payment method, so two transfers in the same asset are shown but cannot be linked. A refund cannot go back to a contract, so the refund page asks for another address of the customer.
- Two stores can use the same address. A payment with a memo of the other store's invoice cannot be linked when that invoice expects this address or that store uses it now. A payment without a memo of your own store can only be linked by someone who can modify the invoices of every store that uses the address, or by a server admin who can modify the invoices of your store. Only the addresses that a store has in its settings now count, also for an asset that is switched off. A store that fills in your address can therefore block the linking of your payments without a memo until a server admin helps.
- The page and the link steps ask Horizon at most 10 times at once per user, followed by one every 6 seconds, like the refund page.
- A refund is saved with its payment before it is sent to Stellar. If the answer gets lost, the refund stays pending and its amount cannot be refunded again until Stellar shows what happened.
- If BTCPay cannot save a payment, for example because the database refuses the write, the listener stops before that payment and tries again on the next poll. It only skips a payment that is really recorded, also when a merchant linked it to another invoice than its memo says.
- The settings screen only turns USDC or EURC on when the store account has a trustline for that asset from Circle. Without it Stellar refuses every payment in that asset to the account. The check is skipped when Horizon cannot be reached, and BTCPay's API does not do it.
- The wallet button offers a network fee of at most 0.02 XLM. Stellar charges only what is needed at that moment, with a minimum of 0.00001 XLM.
- The two public endpoints behind the wallet button use BTCPay's own rate limiter: 10 calls at once from one visitor and 30 from all visitors together, both followed by one every 6 seconds. All IPv6 addresses in the same /64 count as one visitor. The limit for the whole server protects the Horizon requests the listener needs. The limit per visitor needs a reverse proxy that passes on the real address, like BTCPay's own limits per IP address; without one, a visitor can get around it with a made-up X-Forwarded-For header, and can then use up the limit for everyone. A customer who is refused can still pay with the QR code or by hand.
- The plugin is built and packed the same way BTCPay's Plugin Builder does it (`dotnet publish`, then `BTCPayServer.PluginPacker`). The demo runs it inside the official `btcpayserver/btcpayserver:2.5.1` image.

## Not done yet

- A real payment on mainnet. Mainnet was checked against mainnet Horizon (the settings screen and the listener), but no real money has gone through it yet.
- Reading payments through Stellar RPC (`getEvents`). Horizon is used for now.
- A refund signed with the real Varial extension, and a refund on mainnet. Neither has been tested.
- Recording payments made by a contract automatically, for example from a contract wallet. The money arrives, but the invoice stays open and nothing is logged until the merchant links the payment by hand.
- Unlinking a payment. A payment that was linked to the wrong invoice stays there.
- Showing everything that reaches an address. The page with payments that are on no invoice leaves out the XLM that created the account, account merges, claimable balances, and contract calls that Horizon reports as a mint instead of a transfer. It only reads the address in the store's settings now, not an address the store used before.
- A payment that BTCPay keeps refusing to save. The listener retries it forever, and every later payment to that address waits behind it, also for other stores with the same address.
- A limit per user. The 3 addresses per round are counted per store, so someone who makes many stores on the same server can still slow the listener down.
- Paying a EURC invoice with XLM, refunding EURC as XLM, and EURC with the real Varial extension. None of these has been tested with a real transaction.
- Payouts, and other wallets (for example through Stellar Wallets Kit).
- Scanning the QR code with a mobile wallet has not been tested.
- A security review.

## Development

The build and the tests need the BTCPay Server submodule. If you cloned without it, run `git submodule update --init --recursive` first.

Build the plugin with `dotnet build src/Tillstone/Tillstone.csproj -c Debug`. To load it into a local BTCPay checkout for debugging, follow the plugin guide in `submodules/btcpayserver/docs/developers/plugins/`.

Run the tests with `dotnet test --project tests/Tillstone.Tests/Tillstone.Tests.csproj`.

The listener tests, and the tests that link a payment, save settings or submit a payment, use a real Postgres and are skipped when `TESTS_POSTGRES` is not set. To run them too, start a temporary server:

```sh
docker run --rm -d --name tillstone-tests -p 127.0.0.1:55432:5432 -e POSTGRES_HOST_AUTH_METHOD=trust postgres:18.1
export TESTS_POSTGRES="User ID=postgres;Include Error Detail=true;Host=127.0.0.1;Port=55432;Database=btcpayserver"
```

The tests make their own database and drop it at the end. Remove the server with `docker stop tillstone-tests`.

On every push to main, GitHub Actions runs all tests and builds `Tillstone.btcpay` the same way the Plugin Builder does. The file can be downloaded from the run's artifacts. After that it builds the demo images, checks that the demo starts, and publishes them as `latest` and under the commit hash.

## License

MIT, see [LICENSE](LICENSE). Tillstone uses [stellar-dotnet-sdk](https://github.com/Beans-BV/dotnet-stellar-sdk) (Apache-2.0) and is built on [BTCPay Server](https://github.com/btcpayserver/btcpayserver) (MIT).

This is independent software, not affiliated with, sponsored or endorsed by the Stellar Development Foundation.
