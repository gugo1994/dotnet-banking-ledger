# API testing resources

| File | What it is |
|---|---|
| `account-ledger.openapi.json` | OpenAPI 3.1, **exported from the running service** |
| `notification.openapi.json` | OpenAPI 3.1, **exported from the running service** |
| `account-ledger.http` | VS Code REST Client / JetBrains HTTP Client requests |
| `notification.http` | ditto, for the notification service |
| `http-client.env.json` | environments for the `.http` files |
| `banking.postman_collection.json` | 35 requests in 7 folders, runnable in order |
| `banking.postman_environment.json` | Postman environment |

The OpenAPI documents are **exports, not hand-written**. Refresh them after changing a controller:

```bash
curl -s http://localhost:8083/openapi/v1.json -o api/account-ledger.openapi.json
curl -s http://localhost:8084/openapi/v1.json -o api/notification.openapi.json
```

Prose reference with the rules behind each route: [`docs/06-api-routes.md`](../docs/06-api-routes.md).

---

## Setup

```bash
# 1. infrastructure
docker compose up -d postgres kafka && docker compose up kafka-init

# 2. services  (or: docker compose up -d --build account-ledger-service notification-service)
./scripts/run-local.sh

# 3. a token
CUSTOMER_ID=$(uuidgen | tr 'A-Z' 'a-z')
TOKEN=$(python3 scripts/dev-token.py "$CUSTOMER_ID")
```

Paste `TOKEN` into the `token` variable in `http-client.env.json` or the Postman environment.

Interactive references: <http://localhost:8083/scalar/v1> · <http://localhost:8084/scalar/v1>

---

## curl: the complete flow

Every command below is copy-pasteable and was verified against a running stack.

```bash
LEDGER=http://localhost:8083
NOTIFY=http://localhost:8084
AUTH="Authorization: Bearer $TOKEN"
JSON="Content-Type: application/json"
```

### 1 · Tell the notification service how to reach this customer

Contact details live only here — integration events carry masked forms only.

```bash
curl -s -X PUT "$NOTIFY/api/v1/customers/$CUSTOMER_ID/notification-preferences" \
  -H "$AUTH" -H "$JSON" -d '{
    "enabledChannels":["Email","Sms"],
    "subscribedTypes":["DepositCompleted","WithdrawalCompleted","TransferSent","TransferReceived","LowBalance"],
    "preferredLanguage":"en","timeZoneId":"Asia/Yerevan",
    "lowBalanceThreshold":100.00,"lowBalanceCurrency":"USD",
    "emailAddress":"alice@bank.local","phoneNumber":"+37491123456"
  }'
```

### 2 · Make the customer known to the ledger

Normally done by the `bank.customer.created.v1` consumer. CustomerService is not built yet
(see [STATUS.md](../docs/STATUS.md)), so seed the projection directly:

```bash
docker exec banking-postgres psql -U ledger_svc -d banking_ledger -c \
  "INSERT INTO customer_snapshots (customer_id, status, updated_at_utc)
   VALUES ('$CUSTOMER_ID','Active', now()) ON CONFLICT DO NOTHING;"
```

### 3 · Open two accounts

```bash
ACC_A=$(curl -s -X POST "$LEDGER/api/v1/accounts" -H "$AUTH" -H "$JSON" \
  -H "Idempotency-Key: $(uuidgen)" \
  -d "{\"customerId\":\"$CUSTOMER_ID\",\"currency\":\"USD\",\"lowBalanceThreshold\":100}" \
  | python3 -c "import sys,json;print(json.load(sys.stdin)['accountId'])")

ACC_B=$(curl -s -X POST "$LEDGER/api/v1/accounts" -H "$AUTH" -H "$JSON" \
  -H "Idempotency-Key: $(uuidgen)" \
  -d "{\"customerId\":\"$CUSTOMER_ID\",\"currency\":\"USD\"}" \
  | python3 -c "import sys,json;print(json.load(sys.stdin)['accountId'])")
```

### 4 · Move money

```bash
DEP_KEY=$(uuidgen)

curl -s -X POST "$LEDGER/api/v1/accounts/$ACC_A/deposits" \
  -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $DEP_KEY" \
  -d '{"amount":1000.00,"currency":"USD","description":"initial funding"}'

curl -s -X POST "$LEDGER/api/v1/transfers" \
  -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(uuidgen)" \
  -d "{\"sourceAccountId\":\"$ACC_A\",\"destinationAccountId\":\"$ACC_B\",\"amount\":250.00,\"currency\":\"USD\"}"

curl -s -X POST "$LEDGER/api/v1/accounts/$ACC_B/withdrawals" \
  -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(uuidgen)" \
  -d '{"amount":100.00,"currency":"USD"}'
```

### 5 · Read the balances

Three different numbers. A withdrawal is checked against `spendableBalance`.

```bash
curl -s "$LEDGER/api/v1/accounts/$ACC_A/balance" -H "$AUTH"
# {"ledgerBalance":750.0,"availableBalance":750.0,"heldAmount":0,"spendableBalance":750.0,...}
```

### 6 · Idempotency, the part that matters

```bash
# Same key + same body -> stored response replayed, NO second ledger effect.
curl -s -i -X POST "$LEDGER/api/v1/accounts/$ACC_A/deposits" \
  -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $DEP_KEY" \
  -d '{"amount":1000.00,"currency":"USD","description":"initial funding"}' \
  | grep -i "^HTTP\|idempotency-replayed"
# HTTP/1.1 201 Created
# Idempotency-Replayed: true

# Same key + different body -> 409, because a client bug must not silently
# receive the answer to a different question.
curl -s -X POST "$LEDGER/api/v1/accounts/$ACC_A/deposits" \
  -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $DEP_KEY" \
  -d '{"amount":5000.00,"currency":"USD"}'
# {"status":409,"errorCode":"idempotency_key_reuse",...}
```

### 7 · Holds — the card-authorisation model

```bash
HOLD=$(curl -s -X POST "$LEDGER/api/v1/accounts/$ACC_A/holds" \
  -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(uuidgen)" \
  -d '{"amount":120.00,"currency":"USD","reason":"card authorisation"}' \
  | python3 -c "import sys,json;print(json.load(sys.stdin)['holdId'])")

# ledgerBalance unchanged, availableBalance down by 120 — nothing has moved yet.
curl -s "$LEDGER/api/v1/accounts/$ACC_A/balance" -H "$AUTH"

# Capture LESS than was held; the difference is released. THIS writes the entry.
curl -s -X POST "$LEDGER/api/v1/accounts/$ACC_A/holds/$HOLD/capture" \
  -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(uuidgen)" \
  -d '{"amount":104.00,"currency":"USD"}'
```

### 8 · What the customer was told

The pipeline is asynchronous — allow a few seconds for
outbox → Kafka → consumer → inbox → delivery.

```bash
sleep 5
curl -s "$NOTIFY/api/v1/customers/$CUSTOMER_ID/notifications?pageSize=20" -H "$AUTH" \
  | python3 -c "
import sys,json
for n in json.load(sys.stdin)['items']:
    print(f\"{n['type']:20} {n['channel']:6} {n['status']:7} -> {n['recipientMasked']}\")
    print('   ', n['body'])"
```

```
TransferSent         Sms    Sent    -> +374*****456
    Sent 250.00 USD to ****************0020. Bal 750.00 USD.
DepositCompleted     Email  Sent    -> a***e@bank.local
    1000.00 USD was credited to your account ****************0019. Your available balance is now 1000.00 USD.
```

Account numbers are masked, recipients are masked, and the response has **no field capable of
carrying the real address**.

### 9 · Error shapes

```bash
# 422 with the exact shortfall — and the decline is still recorded and notified.
curl -s -X POST "$LEDGER/api/v1/accounts/$ACC_A/withdrawals" \
  -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(uuidgen)" \
  -d '{"amount":999999.00,"currency":"USD"}'

# 400 invalid_money — 10.005 is more precise than USD allows. Rejected, not rounded.
curl -s -X POST "$LEDGER/api/v1/accounts/$ACC_A/deposits" \
  -H "$AUTH" -H "$JSON" -H "Idempotency-Key: $(uuidgen)" \
  -d '{"amount":10.005,"currency":"USD"}'

# 400 validation_failed — the header is mandatory on financial routes.
# (Model binding rejects it before IdempotencyFilter runs, so the code is
#  validation_failed rather than the filter's missing_idempotency_key.)
curl -s -X POST "$LEDGER/api/v1/accounts/$ACC_A/deposits" \
  -H "$AUTH" -H "$JSON" -d '{"amount":10.00,"currency":"USD"}'
```

### 10 · Forcing provider failures

The simulated senders honour deterministic triggers in the address:

```bash
curl -s -X PUT "$NOTIFY/api/v1/customers/$CUSTOMER_ID/notification-preferences" \
  -H "$AUTH" -H "$JSON" -d '{
    "enabledChannels":["Email","Push"],"subscribedTypes":["DepositCompleted"],
    "preferredLanguage":"en","timeZoneId":"UTC",
    "emailAddress":"transient-fail@bank.local",
    "pushDeviceToken":"permanent-fail-token-0123456789"
  }'
```

Then post a deposit and watch: e-mail retries 4× with 2s/4s/8s backoff before failing; push fails
on attempt 1 and is never retried.

---

## Scripted alternative

`./scripts/demo.sh` runs the ledger flow end to end and additionally asserts double-entry balance,
reconciliation, idempotent replay and concurrent-withdrawal safety.
