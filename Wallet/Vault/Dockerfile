FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Core/RePay.Vault.Core.csproj Core/
COPY Host/RePay.Vault.Host.csproj Host/
RUN dotnet restore Host/RePay.Vault.Host.csproj
COPY Core ./Core
COPY Host ./Host
RUN dotnet publish Host/RePay.Vault.Host.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish ./
COPY tarout-db-ca.crt /app/tarout-db-ca.crt
ENV REPAY_VAULT_DB_CA_PATH=/app/tarout-db-ca.crt
ENV ASPNETCORE_URLS=http://0.0.0.0:10000
USER $APP_UID
EXPOSE 10000
ENTRYPOINT ["dotnet","RePay.Vault.Host.dll"]
