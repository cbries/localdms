# syntax=docker/dockerfile:1
# LocalDMS – Weboberfläche und HTTP-API (Razor Pages + Minimal APIs).
# Build-Kontext ist die Repository-Wurzel:  docker build -f docker/web.Dockerfile -t localdms-web .
ARG NODE_IMAGE=node:22-alpine
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0-noble

# 1) Oberflächen-Assets: Tailwind-CSS, Font Awesome und PDF.js werden lokal gebaut (zur Laufzeit keine CDNs).
FROM ${NODE_IMAGE} AS assets
WORKDIR /src/Dms.Web
COPY src/Dms.Web/package.json src/Dms.Web/package-lock.json ./
RUN --mount=type=cache,id=localdms-npm,target=/root/.npm,sharing=locked \
    npm ci --no-audit --no-fund
COPY src/Dms.Web/ ./
RUN npm run build

# 2) .NET-Build (Restore getrennt von den Quellen, damit Code-Änderungen den Paket-Cache nicht invalidieren).
FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/Dms.Core/Dms.Core.csproj src/Dms.Core/
COPY src/Dms.Infrastructure/Dms.Infrastructure.csproj src/Dms.Infrastructure/
COPY src/Dms.Web/Dms.Web.csproj src/Dms.Web/
RUN --mount=type=cache,id=localdms-nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet restore src/Dms.Web/Dms.Web.csproj
COPY src/Dms.Core/ src/Dms.Core/
COPY src/Dms.Infrastructure/ src/Dms.Infrastructure/
COPY src/Dms.Web/ src/Dms.Web/
COPY --from=assets /src/Dms.Web/wwwroot/css/app.css src/Dms.Web/wwwroot/css/app.css
COPY --from=assets /src/Dms.Web/wwwroot/lib/ src/Dms.Web/wwwroot/lib/
ARG SOURCE_REVISION=
RUN --mount=type=cache,id=localdms-nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet publish src/Dms.Web/Dms.Web.csproj -c Release -o /app --no-restore \
        -p:SkipFrontendBuild=true -p:UseAppHost=false -p:SourceRevisionId="${SOURCE_REVISION}"

# 3) Laufzeit-Image: ASP.NET Core auf Ubuntu 24.04, ohne SDK und ohne Node.
FROM ${RUNTIME_IMAGE} AS runtime
# „upgrade“ spielt Sicherheitsupdates ein, die neuer als das Basis-Image sind (z. B. glibc).
RUN export DEBIAN_FRONTEND=noninteractive \
    && apt-get update \
    && apt-get upgrade -y \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*
ENV HOME=/tmp \
    ASPNETCORE_HTTP_PORTS=8080 \
    Storage__DataRoot=/data \
    DMS_HEALTHCHECK_URL=http://127.0.0.1:8080/health
WORKDIR /app
COPY --from=build /app ./
RUN mkdir -p /data && chown "${APP_UID}:${APP_UID}" /data
# Nicht als root laufen. docker-compose.yml setzt die Benutzer-ID passend zum Datenordner (DMS_UID/DMS_GID).
USER ${APP_UID}
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=90s --retries=3 \
    CMD curl -fsS -o /dev/null "$DMS_HEALTHCHECK_URL" || exit 1
LABEL org.opencontainers.image.title="LocalDMS Web" \
      org.opencontainers.image.description="Weboberfläche und API des lokalen KI-Dokumentenmanagementsystems" \
      org.opencontainers.image.vendor="LocalDMS"
ENTRYPOINT ["dotnet", "Dms.Web.dll"]
