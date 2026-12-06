#!/bin/bash

# FeenQR Launcher
# Unified Docker Compose launcher for both direct and container-scoped OpenVPN modes.
# Both modes use the exact same stack, Qdrant volume, and http://localhost:8080 URL.
#
# Usage:
#   ./launch.sh [web] [--vpn] [--no-build]
#
# Without --vpn: starts feenqr-web + feenqr-qdrant via Docker Compose (VPN_ENABLED=false).
# With --vpn:    starts the exact same stack with OpenVPN running *inside* feenqr-web
#                (VPN_ENABLED=true). The host's traffic is never routed through the VPN.
#                Uses vpn/feenqr.ovpn (or the first vpn/*.ovpn).

set -u

echo "FeenQR"
echo "======================="
echo ""

PROJECT_ROOT="$(cd "$(dirname "$0")" && pwd)"
cd "$PROJECT_ROOT"

if [ ! -f "QuantResearchAgent.csproj" ]; then
    echo " Error: Please run this script from the FeenQR root directory"
    exit 1
fi

MODE="web"
USE_VPN=0
BUILD_FLAG="--build"
VPN_CONFIG_ARG=""
VPN_AUTH_ARG=""

usage() {
    cat <<'EOF'
Usage: ./launch.sh [web] [options]

Options:
  --vpn               Enable OpenVPN inside the feenqr-web container only.
                      The host is not routed through the tunnel.
                      Uses vpn/feenqr.ovpn or the first vpn/*.ovpn.
  --no-build          Start containers without rebuilding the Docker image.
  -h, --help          Show this help.

Both `./launch.sh web` and `./launch.sh web --vpn` run the same Docker Compose
stack (feenqr-web + feenqr-qdrant) on http://localhost:8080 and share the same
Qdrant storage and browser localStorage origin.

Container VPN:
  Put the profile at vpn/feenqr.ovpn. If it uses auth-user-pass, put the
  credentials in vpn/auth.txt (username on line 1, password on line 2).

Examples:
  ./launch.sh web
  ./launch.sh web --vpn
  ./launch.sh web --vpn --no-build
EOF
}

while [ $# -gt 0 ]; do
    case "$1" in
        web|cli)
            MODE="$1"
            shift
            ;;
        --vpn)
            USE_VPN=1
            shift
            if [ $# -gt 0 ] && [ "${1#-}" = "$1" ]; then
                VPN_CONFIG_ARG="$1"
                shift
            fi
            ;;
        --vpn=*)
            USE_VPN=1
            VPN_CONFIG_ARG="${1#--vpn=}"
            shift
            ;;
        --vpn-config)
            USE_VPN=1
            if [ $# -lt 2 ]; then
                echo " Error: --vpn-config requires a file path"
                exit 2
            fi
            VPN_CONFIG_ARG="$2"
            shift 2
            ;;
        --vpn-auth)
            if [ $# -lt 2 ]; then
                echo " Error: --vpn-auth requires a file path"
                exit 2
            fi
            VPN_AUTH_ARG="$2"
            shift 2
            ;;
        --no-build)
            BUILD_FLAG=""
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo " Error: Unknown option: $1"
            echo ""
            usage
            exit 2
            ;;
    esac
done

if [ "$MODE" != "web" ]; then
    echo " The CLI has been archived and is no longer built (see Archive/Cli/README.md)."
    echo " Use the web interface instead:  ./launch.sh web"
    echo ""
    echo " To restore the CLI, follow the 'How to restore it' steps in Archive/Cli/README.md."
    exit 1
fi

if ! command -v docker >/dev/null 2>&1; then
    echo " Error: Docker is required to run FeenQR."
    exit 1
fi
if ! docker compose version >/dev/null 2>&1; then
    echo " Error: Docker Compose v2 is required (docker compose)."
    exit 1
fi

# Ensure bind-mounted directories exist before Docker Compose starts.
mkdir -p "$PROJECT_ROOT/logs" "$PROJECT_ROOT/WebApp/Server/uploads" "$PROJECT_ROOT/vpn"

if [ "$USE_VPN" = "1" ]; then
    if [ -n "$VPN_CONFIG_ARG" ]; then
        echo " Error: custom profile paths are not supported with --vpn."
        echo " Place the profile at $PROJECT_ROOT/vpn/feenqr.ovpn"
        echo " (or use the first vpn/*.ovpn)."
        exit 2
    fi

    if [ -n "$VPN_AUTH_ARG" ]; then
        echo " Error: custom auth paths are not supported with --vpn."
        echo " Place the credentials at $PROJECT_ROOT/vpn/auth.txt."
        exit 2
    fi

    if ! find "$PROJECT_ROOT/vpn" -maxdepth 1 -type f -name '*.ovpn' 2>/dev/null | grep -q .; then
        echo " Error: no OpenVPN profile found in $PROJECT_ROOT/vpn"
        echo " Place your provider's .ovpn at $PROJECT_ROOT/vpn/feenqr.ovpn"
        echo " (or add any single vpn/*.ovpn)."
        exit 1
    fi

    export VPN_ENABLED="true"
    export VPN_SET_DNS="true"
    echo " Starting FeenQR (Docker Compose + container OpenVPN)."
    echo " Host traffic is not routed through the VPN."
else
    export VPN_ENABLED="false"
    export VPN_SET_DNS="false"
    echo " Starting FeenQR (Docker Compose, direct network / no VPN)."
fi

echo " Web UI: http://localhost:8080"
echo ""

if [ -n "$BUILD_FLAG" ]; then
    exec docker compose \
        -f "$PROJECT_ROOT/docker-compose.yml" \
        -f "$PROJECT_ROOT/docker-compose.vpn.yml" \
        up --build
else
    exec docker compose \
        -f "$PROJECT_ROOT/docker-compose.yml" \
        -f "$PROJECT_ROOT/docker-compose.vpn.yml" \
        up
fi
