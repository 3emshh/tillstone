# Testnet helper used in the demo: creates funded test accounts and sends test payments.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble AS build
WORKDIR /src
COPY tools/Tillstone.TestPayer/ ./
RUN dotnet publish Tillstone.TestPayer.csproj -c Release -o /out

FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble
WORKDIR /app
COPY --from=build /out ./
ENTRYPOINT ["dotnet", "Tillstone.TestPayer.dll"]
