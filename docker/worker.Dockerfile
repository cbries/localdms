# syntax=docker/dockerfile:1
# LocalDMS – Hintergrundverarbeitung (Import, Textextraktion, OCR, Vorschauen, KI-Analyse, Embeddings).
# Build-Kontext ist die Repository-Wurzel:  docker build -f docker/worker.Dockerfile -t localdms-worker .
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0-noble

FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/Dms.Core/Dms.Core.csproj src/Dms.Core/
COPY src/Dms.Infrastructure/Dms.Infrastructure.csproj src/Dms.Infrastructure/
COPY src/Dms.Worker/Dms.Worker.csproj src/Dms.Worker/
RUN --mount=type=cache,id=localdms-nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet restore src/Dms.Worker/Dms.Worker.csproj
COPY src/Dms.Core/ src/Dms.Core/
COPY src/Dms.Infrastructure/ src/Dms.Infrastructure/
COPY src/Dms.Worker/ src/Dms.Worker/
ARG SOURCE_REVISION=
RUN --mount=type=cache,id=localdms-nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet publish src/Dms.Worker/Dms.Worker.csproj -c Release -o /app --no-restore \
        -p:UseAppHost=false -p:SourceRevisionId="${SOURCE_REVISION}"

# Laufzeit: ASP.NET-Core-Runtime (die Identity-/DataProtection-Pakete benötigen das Shared Framework)
# plus OCR-Werkzeuge. LibreOffice (alte Office-Formate, Office-Vorschauen) lässt sich mit INSTALL_LIBREOFFICE=false weglassen.
FROM ${RUNTIME_IMAGE} AS runtime
ARG INSTALL_LIBREOFFICE=true
# „upgrade“ spielt Sicherheitsupdates ein, die neuer als das Basis-Image sind (z. B. glibc).
RUN set -eux; \
    packages="ocrmypdf tesseract-ocr tesseract-ocr-deu tesseract-ocr-eng tesseract-ocr-osd poppler-utils ghostscript curl"; \
    if [ "${INSTALL_LIBREOFFICE}" = "true" ]; then \
        packages="${packages} libreoffice-writer-nogui libreoffice-calc-nogui libreoffice-impress-nogui \
                  fonts-liberation2 fonts-dejavu-core fonts-crosextra-carlito fonts-crosextra-caladea"; \
    fi; \
    export DEBIAN_FRONTEND=noninteractive; \
    apt-get update; \
    apt-get upgrade -y; \
    apt-get install -y --no-install-recommends ${packages}; \
    rm -rf /var/lib/apt/lists/*
ENV HOME=/tmp \
    OMP_THREAD_LIMIT=1 \
    Storage__DataRoot=/data \
    Worker__HeartbeatFile=/tmp/dms-worker-heartbeat
WORKDIR /app
COPY --from=build /app ./
RUN mkdir -p /data && chown "${APP_UID}:${APP_UID}" /data
USER ${APP_UID}
# Der Worker schreibt alle 5 s einen Heartbeat; älter als 2 Minuten bedeutet: hängt oder läuft nicht.
HEALTHCHECK --interval=30s --timeout=5s --start-period=120s --retries=3 \
    CMD test -n "$(find "$Worker__HeartbeatFile" -mmin -2 2>/dev/null)" || exit 1
LABEL org.opencontainers.image.title="LocalDMS Worker" \
      org.opencontainers.image.description="Hintergrundverarbeitung des lokalen KI-Dokumentenmanagementsystems (OCR, KI, Embeddings)" \
      org.opencontainers.image.vendor="LocalDMS"
ENTRYPOINT ["dotnet", "Dms.Worker.dll"]
