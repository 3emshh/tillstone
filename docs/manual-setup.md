# Set it up by hand

The [README](../README.md#how-to-run) has the quick way: one `setup` command that does most of this for you. These are the same steps by hand, for an empty demo. Run all commands in the `tillstone` folder.

- [Start the demo](#start-the-demo)
- [Build the images yourself](#build-the-images-yourself)
- [Create two testnet accounts](#create-two-testnet-accounts)
- [Pay an invoice in XLM](#pay-an-invoice-in-xlm)
- [Pay an invoice in USDC](#pay-an-invoice-in-usdc)
- [Pay a USDC invoice with XLM](#pay-a-usdc-invoice-with-xlm)
- [Pay an invoice in EURC](#pay-an-invoice-in-eurc)
- [Pay with the Varial browser wallet](#pay-with-the-varial-browser-wallet)
- [Stop](#stop)

## Start the demo

```sh
git clone https://github.com/3emshh/tillstone.git
cd tillstone
docker compose -f demo/docker-compose.yml up -d
```

This downloads ready-made images that GitHub Actions built from this repository. They are for x86-64 and arm64. If you downloaded them before, get the latest ones first:

```sh
docker compose -f demo/docker-compose.yml --profile tools pull
```

BTCPay Server needs some time after it starts. Then open http://localhost:14142. The first account you register becomes the server admin. Create a store.

## Build the images yourself

Do this when you want to build everything yourself, or on a processor without ready-made images. The first build takes a few minutes.

```sh
git submodule update --init --recursive
docker compose -f demo/docker-compose.yml --profile tools build
docker compose -f demo/docker-compose.yml up -d
```

Building the images yourself has only been tested on x86-64.

## Create two testnet accounts

The repo has a small helper, the test payer. It creates testnet accounts, funds them with Friendbot and sends test payments. It runs in a container and keeps its testnet keys in a Docker volume, outside the repository.

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer new-account merchant
docker compose -f demo/docker-compose.yml run --rm testpayer new-account customer
```

Each command prints the account's public address, which starts with G. To see an address again, run `testpayer address` with the name:

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer address merchant
```

## Pay an invoice in XLM

1. In BTCPay, open Wallets > Stellar, paste the merchant address, turn on "Accept XLM" and save.
2. Go to Invoices > Create Invoice and make an invoice, for example of 1 USD. Open its checkout and note the XLM amount and the memo.
3. Pay it from the customer account:

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer pay customer <merchant address> <amount> <memo>
```

Write the amount with a point, not a comma. A few seconds later the checkout shows the invoice as paid.

## Pay an invoice in USDC

Both accounts need a USDC trustline, and the customer needs some test USDC.

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer trust merchant USDC
docker compose -f demo/docker-compose.yml run --rm testpayer trust customer USDC
```

There are two ways to get test USDC for the customer:

- Circle's faucet at https://faucet.circle.com. Choose USDC and Stellar Testnet, and fill in the customer address.
- Buy it on the testnet exchange with a payment from the customer to itself. This buys 3 USDC for at most 5 XLM. It worked on 22 December 2026 and needs someone to offer USDC there.

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer pay-path customer <customer address> 3 " " USDC XLM 5
```

Then turn on "Accept USDC (Circle)" under Wallets > Stellar and save. Pick USDC on the checkout of a new invoice, and pay:

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer pay customer <merchant address> <amount> <memo> USDC
```

## Pay a USDC invoice with XLM

The store still receives exactly the USDC amount. The Stellar exchange converts the customer's XLM on the way. The merchant needs the USDC trustline, the customer does not.

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer pay-path customer <merchant address> <usdc amount> <memo> USDC XLM 5
```

The last number is the most XLM the customer is willing to spend.

## Pay an invoice in EURC

Both accounts need a EURC trustline, and the customer needs some test EURC.

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer trust merchant EURC
docker compose -f demo/docker-compose.yml run --rm testpayer trust customer EURC
```

Get test EURC for the customer address from Circle's faucet at https://faucet.circle.com (choose EURC and Stellar Testnet). On 22 December 2026 EURC could not be bought with XLM on testnet.

If you used `setup`, the names `merchant` and `customer` are the accounts it made. `testpayer address customer` prints the address for the faucet.

Then turn on "Accept EURC (Circle)" under Wallets > Stellar and save. Pick EURC on the checkout of a new invoice, and pay:

```sh
docker compose -f demo/docker-compose.yml run --rm testpayer pay customer <merchant address> <amount> <memo> EURC
```

Without test EURC, Stellar refuses this payment and the test payer says that the account has too little to send it.

## Pay with the Varial browser wallet

With this wallet you do not copy anything: it gets the address, the amount and the memo from Tillstone. It needs a store with a Stellar address, made by `setup` or by hand. It was tested in Chrome.

1. Install [Varial Wallet](https://chromewebstore.google.com/detail/bcacfldlkkdogcmkkibnjlakofdplcbk) (formerly Freighter), create a wallet and switch it to Test Net.
2. Fund the wallet with testnet XLM by opening `https://friendbot.stellar.org/?addr=<your wallet address>`.
3. Open the checkout of a new invoice and choose XLM, USDC or EURC. Click "Pay with Varial", then approve the connection and the payment in the wallet.

The button only shows when the extension is installed, so reload the checkout if it was already open. The wallet does not need any USDC: for a USDC invoice Tillstone then builds a payment that converts XLM on the way. For EURC that did not work on testnet on 22 December 2026, so there the wallet needs EURC itself.

To refund a payment, you need a wallet with enough of the currency you refund. Any account can pay the refund, also one that is not the store's, except the account that receives it. Open the invoice in BTCPay, click "Refund" in the table "Stellar payments", and then "Continue with Varial". A refund in XLM with the real extension was tested on 24 December 2026. Refunds in USDC and EURC with it have not been tested.

## Stop

```sh
docker compose -f demo/docker-compose.yml down
```

The data of BTCPay and the testnet keys stay in Docker volumes, and `up -d` starts the demo again with the same data. You then have to log in to BTCPay again. To delete them too, use this command. The profile is needed for the volume with the keys.

```sh
docker compose -f demo/docker-compose.yml --profile tools down -v
```

Stellar resets its testnet now and then. After a reset, delete the data with the command above and run `setup` again.

If you started the demo before 24 December 2026, Docker still knows it as `demo`. Add `-p demo` after `docker compose` to stop or start that one.
