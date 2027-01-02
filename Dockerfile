# Compile the API and the migration/seed CLI with the same SDK and lockfiles.
FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:d50f6bd1a60bcc7a16eb0ea542e5663a7ddba5308a35f106c53e5c4465873831 AS dotnet-build
WORKDIR /source
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/ src/
RUN dotnet restore src/Api --locked-mode && dotnet restore src/Database --locked-mode

# The one-shot setup image needs only the published CLI and the .NET runtime.
FROM dotnet-build AS setup-build
RUN dotnet publish src/Database --configuration Release --no-restore --output /out

FROM mcr.microsoft.com/dotnet/runtime:11.0.1@sha256:1799541dc189be2b0f17890bfa9900572769342657518de4d0fc2ceba36e76c1 AS setup
WORKDIR /app
COPY --from=setup-build /out/ ./
USER app
ENTRYPOINT ["dotnet", "PaymentsLedger.Database.dll"]

# Build the checked-in client contract and wallet assets without the .NET SDK.
FROM node:26.15.1-bookworm-slim@sha256:91800df00693b328158b9ed5ed77eb28d63afdba500fed37789eed57dc17e214 AS web-build
WORKDIR /web
RUN npm install --global pnpm@12.31.0
COPY web/ ./
RUN pnpm install --frozen-lockfile && pnpm build

FROM dotnet-build AS api-build
RUN dotnet publish src/Api --configuration Release --no-restore --output /out

# Serve the wallet and API from one origin using an unprivileged runtime account.
FROM mcr.microsoft.com/dotnet/aspnet:11.0.1@sha256:7307feb1b08419ff3d001b9f0280fbc090f5ec31f8de3caddac5b460e9e284a9 AS app
WORKDIR /app
COPY --from=api-build /out/ ./
COPY --from=web-build /web/dist/ ./wwwroot/
ENV ASPNETCORE_HTTP_PORTS=4231
EXPOSE 4231
USER app
ENTRYPOINT ["dotnet", "PaymentsLedger.Api.dll"]
