# Builds the Tillstone plugin the way BTCPay's Plugin Builder does (dotnet publish, then
# BTCPayServer.PluginPacker) and installs it into the official BTCPay Server 2.5.1 image.
# For local demos and judging only.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.405-noble AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/Tillstone/Tillstone.csproj -c Release -o /out/publish \
 && dotnet run --project submodules/btcpayserver/BTCPayServer.PluginPacker/BTCPayServer.PluginPacker.csproj -- /out/publish Tillstone /out/pack \
 && mkdir -p /out/plugins \
 && cp "$(find /out/pack -name Tillstone.btcpay)" /out/plugins/Tillstone.btcpay \
 && echo "install:Tillstone" > /out/plugins/commands

FROM btcpayserver/btcpayserver:2.5.1
LABEL org.opencontainers.image.source=https://github.com/3emshh/tillstone
# BTCPay installs a queued plugin from this folder on its first start.
COPY --from=build /out/plugins/ /root/.btcpayserver/Plugins/
