# Testnet helper used in the demo: creates funded test accounts and sends test payments.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.405-noble AS build
WORKDIR /src
COPY tools/Tillstone.TestPayer/ ./
RUN dotnet publish Tillstone.TestPayer.csproj -c Release -o /out

FROM mcr.microsoft.com/dotnet/runtime:10.0-noble
LABEL org.opencontainers.image.source=https://github.com/3emshh/tillstone
WORKDIR /app
COPY --from=build /out ./
COPY LICENSE THIRD_PARTY_NOTICES.md ./
ENTRYPOINT ["dotnet", "Tillstone.TestPayer.dll"]
