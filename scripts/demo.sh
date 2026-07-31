#!/usr/bin/env bash
# =============================================================================
# End-to-end demo of the Account + Ledger service.
#
# Proves, against a running service and a real PostgreSQL:
#   accounts open -> deposit -> transfer -> withdraw -> balances correct
#   every journal entry balances (double entry)
#   materialised balance == sum of ledger lines (reconciliation)
#   idempotent replay produces no second ledger effect
#   same key + different body is rejected
#   concurrent withdrawals cannot overdraw
#
# Usage:  ./scripts/demo.sh [base-url]
# =============================================================================
set -euo pipefail

BASE="${1:-http://localhost:8083}"
API="$BASE/api/v1"
PG_CONTAINER="${PG_CONTAINER:-banking-postgres}"
CUSTOMER_ID="${CUSTOMER_ID:-$(uuidgen | tr 'A-Z' 'a-z')}"

command -v python3 >/dev/null || { echo "python3 is required"; exit 1; }

TOKEN="$(python3 "$(dirname "$0")/dev-token.py" "$CUSTOMER_ID")"
AUTH="Authorization: Bearer $TOKEN"
JSON="Content-Type: application/json"
key() { uuidgen; }
field() { python3 -c "import sys,json;d=json.load(sys.stdin);print(d.get('$1',d))"; }

psql_() { docker exec "$PG_CONTAINER" psql -U ledger_svc -d banking_ledger "$@"; }

echo "== 0. health =========================================================="
curl -sf "$BASE/health/ready" | python3 -m json.tool | head -5

echo
echo "== 0b. seed the local customer projection ============================="
# In the full system this row is written by the bank.customer.created.v1 consumer.
psql_ -c "INSERT INTO customer_snapshots (customer_id, status, updated_at_utc)
          VALUES ('$CUSTOMER_ID','Active', now()) ON CONFLICT DO NOTHING;" >/dev/null
echo "   customer $CUSTOMER_ID active"

echo
echo "== 1. open two accounts =============================================="
A=$(curl -sf -X POST "$API/accounts" -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(key)" \
     -d "{\"customerId\":\"$CUSTOMER_ID\",\"currency\":\"USD\",\"lowBalanceThreshold\":50}" | field accountId)
B=$(curl -sf -X POST "$API/accounts" -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(key)" \
     -d "{\"customerId\":\"$CUSTOMER_ID\",\"currency\":\"USD\"}" | field accountId)
echo "   A = $A"
echo "   B = $B"

echo
echo "== 2. deposit 1000.00 into A ========================================="
DEP_KEY=$(key)
curl -sf -X POST "$API/accounts/$A/deposits" -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $DEP_KEY" \
  -d '{"amount":1000.00,"currency":"USD","description":"initial funding"}' \
  | python3 -c "import sys,json;d=json.load(sys.stdin);print('  ',d['type'],d['status'],d['amount'],d['currency'],d['reference'])"

echo "== 3. transfer 250.00 A -> B ========================================="
curl -sf -X POST "$API/transfers" -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(key)" \
  -d "{\"sourceAccountId\":\"$A\",\"destinationAccountId\":\"$B\",\"amount\":250.00,\"currency\":\"USD\"}" \
  | python3 -c "import sys,json;d=json.load(sys.stdin);print('  ',d['type'],d['status'],d['amount'],d['reference'])"

echo "== 4. withdraw 100.00 from B ========================================="
curl -sf -X POST "$API/accounts/$B/withdrawals" -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(key)" \
  -d '{"amount":100.00,"currency":"USD"}' \
  | python3 -c "import sys,json;d=json.load(sys.stdin);print('  ',d['type'],d['status'],d['amount'],d['reference'])"

echo
echo "== 5. balances (expect A=750.00, B=150.00) =========================="
for acct in "$A" "$B"; do
  curl -sf "$API/accounts/$acct/balance" -H "$AUTH" \
    | python3 -c "import sys,json;d=json.load(sys.stdin);print('   ',d['accountId'][:8],'ledger',d['ledgerBalance'],'| available',d['availableBalance'])"
done

echo
echo "== 6. double entry: every journal entry must balance ================"
psql_ -t -c "
SELECT '   '||j.transaction_reference||'  debits '||
       SUM(CASE WHEN l.direction=1 THEN l.amount ELSE 0 END)||'  credits '||
       SUM(CASE WHEN l.direction=2 THEN l.amount ELSE 0 END)||'  '||
       CASE WHEN SUM(CASE WHEN l.direction=1 THEN l.amount ELSE -l.amount END)=0
            THEN 'BALANCED' ELSE 'UNBALANCED <-- ALARM' END
FROM journal_entries j JOIN ledger_lines l ON l.journal_entry_id=j.id
GROUP BY j.transaction_reference ORDER BY 1;" | grep -v '^$'

echo
echo "== 7. reconciliation: materialised balance vs ledger ================"
psql_ -t -c "
SELECT '   account '||substr(a.id::text,1,8)||'  materialised '||a.ledger_balance||
       '  derived '||COALESCE(SUM(CASE WHEN l.direction=2 THEN l.amount ELSE -l.amount END),0)||'  '||
       CASE WHEN a.ledger_balance=COALESCE(SUM(CASE WHEN l.direction=2 THEN l.amount ELSE -l.amount END),0)
            THEN 'CONSISTENT' ELSE 'MISMATCH <-- ALARM' END
FROM accounts a LEFT JOIN ledger_lines l
  ON l.posting_account_reference=a.id AND l.posting_account_kind=1
WHERE a.id IN ('$A','$B') GROUP BY a.id, a.ledger_balance;" | grep -v '^$'

echo
echo "== 8. idempotency: replay the deposit with the SAME key ============="
REPLAY=$(curl -sf -i -X POST "$API/accounts/$A/deposits" -H "$AUTH" -H "$JSON" \
  -H "Idempotency-Key: $DEP_KEY" -d '{"amount":1000.00,"currency":"USD","description":"initial funding"}')
echo "$REPLAY" | grep -iE "^HTTP|idempotency-replayed" | sed 's/^/   /'
echo -n "   balance after replay (must still be 750.0): "
curl -sf "$API/accounts/$A/balance" -H "$AUTH" | field ledgerBalance

echo
echo "== 9. same key, DIFFERENT body -> 409 ==============================="
curl -s -X POST "$API/accounts/$A/deposits" -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $DEP_KEY" \
  -d '{"amount":5000.00,"currency":"USD"}' \
  | python3 -c "import sys,json;d=json.load(sys.stdin);print('   HTTP',d['status'],d['errorCode'])"

echo
echo "== 10. concurrency: 10 parallel withdrawals of 100 against 700 ======"
C=$(curl -sf -X POST "$API/accounts" -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(key)" \
     -d "{\"customerId\":\"$CUSTOMER_ID\",\"currency\":\"USD\"}" | field accountId)
curl -sf -o /dev/null -X POST "$API/accounts/$C/deposits" -H "$AUTH" -H "$JSON" \
  -H "Idempotency-Key: $(key)" -d '{"amount":700.00,"currency":"USD"}'
TMP=$(mktemp)
for _ in $(seq 1 10); do
  ( curl -s -o /dev/null -w "%{http_code}\n" -X POST "$API/accounts/$C/withdrawals" \
      -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(key)" \
      -d '{"amount":100.00,"currency":"USD"}' >> "$TMP" ) &
done
wait
echo "   HTTP status counts (expect 7x201, 3x422):"
sort "$TMP" | uniq -c | sed 's/^/     /'
rm -f "$TMP"
echo -n "   final balance (must be exactly 0.0): "
curl -sf "$API/accounts/$C/balance" -H "$AUTH" | field ledgerBalance

echo
echo "== 11. outbox -> Kafka =============================================="
# The publisher polls every 500 ms; give it a moment so the rows show their settled state
# rather than the Pending snapshot taken microseconds after the burst above.
sleep 2
psql_ -t -c "SELECT '   '||event_type||'  ->  '||topic||'  partition '||
  COALESCE(kafka_partition::text,'-')||' offset '||COALESCE(kafka_offset::text,'-')||
  CASE status WHEN 2 THEN '  PUBLISHED' ELSE '  status='||status END
  FROM outbox_messages ORDER BY occurred_at_utc DESC LIMIT 6;" | grep -v '^$'

echo
echo "== demo complete ===================================================="
