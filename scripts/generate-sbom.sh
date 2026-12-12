#!/usr/bin/env bash
set -euo pipefail

out_dir="${1:-build-artifacts/sbom}"
mkdir -p "$out_dir"

echo "Generating NuGet dependency listing..."
dotnet list Dms.slnx package --include-transitive > "$out_dir/nuget-packages.txt"

echo "Generating .NET CycloneDX SBOM..."
dotnet tool restore
dotnet tool run dotnet-CycloneDX Dms.slnx \
  --configuration Release \
  --exclude-test-projects \
  --output-format Json \
  --output "$out_dir" \
  --filename localdms-dotnet.cyclonedx.json

SYFT_VERSION="${SYFT_VERSION:-1.57.2}"
if command -v syft >/dev/null 2>&1; then
  syft_bin="$(command -v syft)"
elif [[ -x "$out_dir/.bin/syft" ]]; then
  syft_bin="$out_dir/.bin/syft"
else
  echo "Installing pinned Syft ${SYFT_VERSION}..."
  mkdir -p "$out_dir/.bin"
  archive="$out_dir/syft.tar.gz"
  curl -fsSL "https://github.com/anchore/syft/releases/download/v${SYFT_VERSION}/syft_${SYFT_VERSION}_linux_amd64.tar.gz" -o "$archive"
  tar -xzf "$archive" -C "$out_dir/.bin" syft
  rm -f "$archive"
  syft_bin="$out_dir/.bin/syft"
fi

generate_image_sbom() {
  local image="$1"
  local filename="$2"
  echo "Generating CycloneDX SBOM for ${image}..."
  "$syft_bin" "docker:${image}" -o cyclonedx-json > "$out_dir/$filename"
}

if [[ "${SBOM_BUILD_IMAGES:-1}" == "1" ]]; then
  if [[ -f .env ]]; then
    docker compose build web worker
  else
    temp_env="$(mktemp)"
    trap 'rm -f "$temp_env"' EXIT
    cat > "$temp_env" <<EOF
POSTGRES_PASSWORD=$(openssl rand -hex 24)
POSTGRES_USER=dms
POSTGRES_DB=dms
DMS_UID=$(id -u)
DMS_GID=$(id -g)
DMS_DATA_DIR=./data
DMS_SOURCES_DIR=./sources
DMS_HTTP_PORT=8080
DMS_BIND_ADDRESS=127.0.0.1
EOF
    docker compose --env-file "$temp_env" build web worker
  fi
fi

generate_image_sbom "localdms-web:latest" "localdms-web.cyclonedx.json"
generate_image_sbom "localdms-worker:latest" "localdms-worker.cyclonedx.json"

docker pull pgvector/pgvector:pg17
generate_image_sbom "pgvector/pgvector:pg17" "postgres-pgvector.cyclonedx.json"
