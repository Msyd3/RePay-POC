FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Core/RePay.Vault.Core.csproj Core/
COPY Host/RePay.Vault.Host.csproj Host/
RUN dotnet restore Host/RePay.Vault.Host.csproj
COPY Core ./Core
COPY Host ./Host
COPY Bridge ./Bridge
RUN dotnet publish Host/RePay.Vault.Host.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
# Tarout's container health check requires curl or wget. Install curl before
# switching to the non-root runtime identity; health checks stay enabled.
USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && curl --version >/dev/null \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app/publish ./
COPY tarout-db-ca.crt /app/tarout-db-ca.crt
ENV REPAY_VAULT_DB_CA_PATH=/app/tarout-db-ca.crt
ENV ASPNETCORE_URLS=http://0.0.0.0:10000
USER $APP_UID
EXPOSE 10000
ENTRYPOINT ["dotnet","RePay.Vault.Host.dll"]
