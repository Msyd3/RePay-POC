FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY RePay.WhatsAppPoc.csproj ./
RUN dotnet restore

COPY . ./
RUN dotnet publish -c Release -o /app/publish --no-restore
RUN dotnet publish tools/ConversationMigration/ConversationMigration.csproj -c Release -o /app/migration

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
# The .NET 10 runtime image is Ubuntu 24.04 (noble), where apt's "chromium" package is only
# a snap stub that cannot run inside a container. Install Google Chrome from Google's apt
# repository instead, and fail the build unless the browser actually runs.
RUN apt-get update \
  && apt-get install -y --no-install-recommends curl ca-certificates gnupg \
  && install -d -m 0755 /etc/apt/keyrings \
  && curl -fsSL https://dl.google.com/linux/linux_signing_key.pub | gpg --dearmor -o /etc/apt/keyrings/google-chrome.gpg \
  && chmod 0644 /etc/apt/keyrings/google-chrome.gpg \
  && echo "deb [arch=amd64 signed-by=/etc/apt/keyrings/google-chrome.gpg] https://dl.google.com/linux/chrome/deb/ stable main" > /etc/apt/sources.list.d/google-chrome.list \
  && apt-get update \
  && apt-get install -y --no-install-recommends google-chrome-stable \
  && rm -rf /var/lib/apt/lists/* \
  && test -x /usr/bin/google-chrome-stable \
  && google-chrome-stable --version
ENV CHROME_PATH=/usr/bin/google-chrome-stable
COPY --from=build /app/publish ./
COPY --from=build /app/migration ./migration
COPY --from=build /src/Wallet/public ./wallet

ENV ASPNETCORE_URLS=http://0.0.0.0:10000
ENV RePay__DataDirectory=/tmp/repay
USER $APP_UID
EXPOSE 10000

ENTRYPOINT ["dotnet", "RePay.WhatsAppPoc.dll"]
