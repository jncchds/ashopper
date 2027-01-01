# The whole app in one image: the API also serves the UI, migrates the database and collects prices in the background.
# Needs only PostgreSQL next to it; see docker-compose.hub.yml. (backend/ and frontend/Dockerfile build the separate
# images of the Azure setup.)
#
# Build stages run on the host architecture: their output is portable, so arm64 images need no emulation.
FROM --platform=$BUILDPLATFORM node:22-alpine AS ui
WORKDIR /ui
COPY frontend/package.json frontend/package-lock.json ./
RUN npm ci
COPY frontend/ ./
RUN npm run build

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS api
WORKDIR /src
COPY backend/Directory.Build.props ./
COPY backend/src/Ashopper.Domain/Ashopper.Domain.csproj src/Ashopper.Domain/
COPY backend/src/Ashopper.Infrastructure/Ashopper.Infrastructure.csproj src/Ashopper.Infrastructure/
COPY backend/src/Ashopper.Api/Ashopper.Api.csproj src/Ashopper.Api/
RUN dotnet restore src/Ashopper.Api
COPY backend/src/ src/
RUN dotnet publish src/Ashopper.Api -c Release -o /out --no-restore -p:OpenApiGenerateDocuments=false

# "chiseled-extra": distroless Ubuntu with ICU/tzdata, runs as non-root.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
WORKDIR /app
COPY --from=api /out .
COPY --from=ui /ui/dist wwwroot
ENV Database__MigrateOnStartup=true \
    Workers__Enabled=true \
    Sources__Fake__Enabled=false \
    Sources__Listings__Enabled=true \
    Http__BehindProxy=false
EXPOSE 8080
ENTRYPOINT ["dotnet", "Ashopper.Api.dll"]
