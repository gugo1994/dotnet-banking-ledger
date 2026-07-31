#!/usr/bin/env bash
# =============================================================================
# Creates every topic explicitly. Auto-topic-creation is DISABLED on the broker
# because an accidental typo in a topic name must fail loudly instead of
# silently creating a topic nobody consumes.
#
# Partition strategy: 3 partitions per topic. The message key is the aggregate
# id (account id / customer id), which guarantees per-account ordering while
# still allowing 3 consumers per group to work in parallel.
# See docs/07-kafka-events.md.
# =============================================================================
set -euo pipefail

BOOTSTRAP="${KAFKA_BOOTSTRAP:-kafka:9092}"
KAFKA_BIN="${KAFKA_BIN:-/opt/kafka/bin}"
PARTITIONS="${PARTITIONS:-3}"
REPLICATION="${REPLICATION:-1}"     # single-broker dev cluster; use >=3 in production

# retention: business events are kept 30 days locally; DLQs 90 days (need triage time)
BUSINESS_RETENTION_MS=$((30 * 24 * 60 * 60 * 1000))
DLQ_RETENTION_MS=$((90 * 24 * 60 * 60 * 1000))

TOPICS=(
  bank.customer.created.v1
  bank.customer.updated.v1
  bank.identity.user-registered.v1
  bank.account.opened.v1
  bank.account.status-changed.v1
  bank.account.blocked.v1
  bank.money.deposited.v1
  bank.money.withdrawn.v1
  bank.money.withdrawal-failed.v1
  bank.transfer.initiated.v1
  bank.transfer.completed.v1
  bank.transfer.failed.v1
  bank.balance.low.v1
  bank.hold.placed.v1
  bank.hold.released.v1
  bank.hold.captured.v1
  bank.notification.requested.v1
  bank.notification.sent.v1
  bank.notification.failed.v1
)

DLQ_TOPICS=(
  bank.dlq.notification.v1
  bank.dlq.audit.v1
  bank.dlq.customer.v1
  bank.dlq.ledger.v1
)

echo "waiting for broker at ${BOOTSTRAP} ..."
for i in $(seq 1 60); do
  if "${KAFKA_BIN}/kafka-broker-api-versions.sh" --bootstrap-server "${BOOTSTRAP}" >/dev/null 2>&1; then
    echo "broker is up"; break
  fi
  sleep 2
done

create () {
  local topic="$1" retention="$2"
  "${KAFKA_BIN}/kafka-topics.sh" --bootstrap-server "${BOOTSTRAP}" \
    --create --if-not-exists --topic "${topic}" \
    --partitions "${PARTITIONS}" --replication-factor "${REPLICATION}" \
    --config retention.ms="${retention}" \
    --config min.insync.replicas=1 \
    >/dev/null
  echo "  topic ready: ${topic}"
}

for t in "${TOPICS[@]}";     do create "$t" "${BUSINESS_RETENTION_MS}"; done
for t in "${DLQ_TOPICS[@]}"; do create "$t" "${DLQ_RETENTION_MS}"; done

echo "all topics created:"
"${KAFKA_BIN}/kafka-topics.sh" --bootstrap-server "${BOOTSTRAP}" --list
