#!/usr/bin/env bash
# =============================================================================
# Starts the implemented services locally against the compose infrastructure.
#
#   ./scripts/run-local.sh          start (ledger :8083, notification :8084)
#   ./scripts/run-local.sh stop     stop them
#
# Infrastructure must already be up:  docker compose up -d postgres kafka
#                                     docker compose up kafka-init
# =============================================================================
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
LOG_DIR="${LOG_DIR:-${TMPDIR:-/tmp}/banking-logs}"
PG_PORT="${POSTGRES_PORT:-55432}"

stop() {
  pkill -f "AccountLedgerService.Api" 2>/dev/null || true
  pkill -f "NotificationService.Api" 2>/dev/null || true
  echo "stopped"
}

[ "${1:-start}" = "stop" ] && { stop; exit 0; }

stop; sleep 1
mkdir -p "$LOG_DIR"

export Kafka__BootstrapServers="localhost:29092"
export Jwt__SigningKey="dev-only-signing-key-change-me-0123456789abcdef0123456789abcdef"
export Jwt__Issuer="https://localhost/banking-identity"
export Jwt__Audience="banking-api"
export ASPNETCORE_ENVIRONMENT=Development

echo "building..."
dotnet build "$ROOT/BankingSystem.sln" -v q --nologo >/dev/null

ASPNETCORE_HTTP_PORTS=8083 \
ConnectionStrings__LedgerDb="Host=localhost;Port=${PG_PORT};Database=banking_ledger;Username=ledger_svc;Password=dev_ledger_pwd" \
nohup dotnet run --project "$ROOT/src/AccountLedgerService/AccountLedgerService.Api" --no-build \
  > "$LOG_DIR/ledger.log" 2>&1 &

ASPNETCORE_HTTP_PORTS=8084 \
ConnectionStrings__NotificationDb="Host=localhost;Port=${PG_PORT};Database=banking_notification;Username=notification_svc;Password=dev_notification_pwd" \
nohup dotnet run --project "$ROOT/src/NotificationService/NotificationService.Api" --no-build \
  > "$LOG_DIR/notification.log" 2>&1 &

printf "waiting for readiness"
for _ in $(seq 1 40); do
  L=$(curl -s -o /dev/null -w "%{http_code}" http://localhost:8083/health/ready 2>/dev/null || echo 000)
  N=$(curl -s -o /dev/null -w "%{http_code}" http://localhost:8084/health/ready 2>/dev/null || echo 000)
  [ "$L" = "200" ] && [ "$N" = "200" ] && { echo; echo "ledger       :8083  ready"; echo "notification :8084  ready"; echo "logs in $LOG_DIR"; exit 0; }
  printf "."; sleep 2
done

echo; echo "services did not become ready; see $LOG_DIR"; exit 1
