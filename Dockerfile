FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/ZatcaConnector.Api/ZatcaConnector.Api.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
# Persist /data on a volume: it holds the invoice chain, documents and encrypted keys. Back it up.
ENV Connector__DataDirectory=/data \
    ASPNETCORE_URLS=http://+:8080
VOLUME ["/data"]
EXPOSE 8080
ENTRYPOINT ["dotnet", "ZatcaConnector.Api.dll"]
