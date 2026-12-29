FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY RePay.WhatsAppPoc.csproj ./
RUN dotnet restore

COPY . ./
RUN dotnet publish -c Release -o /app/publish --no-restore
RUN dotnet publish tools/ConversationMigration/ConversationMigration.csproj -c Release -o /app/migration

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update \
  && apt-get install -y --no-install-recommends curl chromium \
  && rm -rf /var/lib/apt/lists/*
ENV CHROME_PATH=/usr/bin/chromium
COPY --from=build /app/publish ./
COPY --from=build /app/migration ./migration
COPY --from=build /src/Wallet/public ./wallet

ENV ASPNETCORE_URLS=http://0.0.0.0:10000
ENV RePay__DataDirectory=/tmp/repay
USER $APP_UID
EXPOSE 10000

ENTRYPOINT ["dotnet", "RePay.WhatsAppPoc.dll"]
