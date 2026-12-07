#!/usr/bin/env bash
set -euo pipefail

mode=$1
shift
repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
temp="${RUNNER_TEMP:?RUNNER_TEMP must point to a shared directory}/twamp-ci"
mkdir -p -- "$temp"
temp=$(cd -- "$temp" && pwd -P)

# Сохраняем абсолютные пути для apphost, временных файлов и bind mounts из HA smoke.
options=(--rm --init --user "$(id -u):$(id -g)"
    --mount "type=bind,source=$repo,target=$repo"
    --mount "type=bind,source=$temp,target=$temp"
    --env "HOME=$temp" --env "TMPDIR=$temp" --env "RUNNER_TEMP=$temp")

case "$mode" in
    dotnet)
        TWAMP_CLICKHOUSE_PASSWORD=$(openssl rand -hex 24)
        export TWAMP_CLICKHOUSE_PASSWORD
        clickhouse=$(docker run -d -p 127.0.0.1::8123 \
            -e "CLICKHOUSE_PASSWORD=$TWAMP_CLICKHOUSE_PASSWORD" clickhouse/clickhouse-server:25.8-alpine)
        trap 'docker rm -fv "$clickhouse" >/dev/null' EXIT
        export TWAMP_CLICKHOUSE_URL="http://$(docker port "$clickhouse" 8123/tcp)"
        curl --retry 30 --retry-all-errors --retry-delay 1 --fail --silent --show-error "$TWAMP_CLICKHOUSE_URL/ping"
        docker run "${options[@]}" --network host --workdir "$repo" \
            --env TWAMP_CLICKHOUSE_URL --env TWAMP_CLICKHOUSE_PASSWORD \
            mcr.microsoft.com/dotnet/sdk:11.0 dotnet "$@"
        ;;
    go)
        docker build -t twamp-ci-go:1.27.4 - <<'DOCKERFILE'
FROM golang:1.27.4-bookworm
RUN apt-get update && apt-get install -y --no-install-recommends iputils-ping && rm -rf /var/lib/apt/lists/*
DOCKERFILE
        docker run "${options[@]}" --workdir "$repo/go-probe" \
            --env "GOPATH=$temp/go" --env "GOCACHE=$temp/go-build" twamp-ci-go:1.27.4 "$@"
        ;;
    smoke)
        docker build -t twamp-ci-smoke:11.0 - <<'DOCKERFILE'
FROM docker:cli AS docker-cli
FROM mcr.microsoft.com/dotnet/sdk:11.0
RUN apt-get update && apt-get install -y --no-install-recommends python3 iputils-ping libcap2-bin && rm -rf /var/lib/apt/lists/*
COPY --from=docker-cli /usr/local/bin/docker /usr/local/bin/docker
DOCKERFILE
        if [[ "$1" == tests/ha_smoke.py ]]; then
            # ClickHouse и Keeper запускаются соседними контейнерами того же демона.
            options+=(--mount type=bind,source=/var/run/docker.sock,target=/var/run/docker.sock
                --group-add "$(stat -c %g /var/run/docker.sock)")
        fi
        docker run "${options[@]}" --network host --workdir "$repo" \
            --env DOTNET_ROOT=/usr/share/dotnet --env TWAMP_CLICKHOUSE_PASSWORD \
            twamp-ci-smoke:11.0 python3 "$@"
        ;;
    *)
        echo "Usage: bash tests/ci-docker.sh {dotnet|go|smoke} arguments..." >&2
        exit 2
        ;;
esac
