#!/usr/bin/env python3
"""
Mints a development JWT for manual API testing.

DEVELOPMENT ONLY. It signs with the symmetric key from .env, which exists purely so the
repository runs from a single `docker compose up`. A real deployment gets tokens from the
identity service, signed with an asymmetric key it alone holds (see ADR-0011).
"""
import base64, hashlib, hmac, json, sys, time, uuid, os

def b64(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()

def mint(key: str, issuer: str, audience: str, subject: str, customer_id: str,
         roles, permissions, minutes: int = 60) -> str:
    now = int(time.time())
    header = {"alg": "HS256", "typ": "JWT"}
    payload = {
        "sub": subject,
        "customer_id": customer_id,
        "jti": str(uuid.uuid4()),
        "iat": now, "nbf": now, "exp": now + minutes * 60,
        "iss": issuer, "aud": audience,
        "http://schemas.microsoft.com/ws/2008/06/identity/claims/role": roles,
        "perm": permissions,
    }
    signing_input = f"{b64(json.dumps(header).encode())}.{b64(json.dumps(payload).encode())}"
    signature = hmac.new(key.encode(), signing_input.encode(), hashlib.sha256).digest()
    return f"{signing_input}.{b64(signature)}"

ALL_PERMISSIONS = [
    "accounts:read", "accounts:open", "accounts:manage-status", "transactions:read",
    "money:deposit", "money:withdraw", "money:transfer", "holds:manage",
    "customers:read", "customers:write", "notifications:read", "notifications:write", "audit:read",
]

if __name__ == "__main__":
    env = {}
    if os.path.exists(".env"):
        for line in open(".env"):
            if "=" in line and not line.startswith("#"):
                k, v = line.strip().split("=", 1)
                env[k] = v
    customer_id = sys.argv[1] if len(sys.argv) > 1 else str(uuid.uuid4())
    role = sys.argv[2] if len(sys.argv) > 2 else "administrator"
    print(mint(
        env.get("JWT_SIGNING_KEY", "dev-only-signing-key-change-me-0123456789abcdef0123456789abcdef"),
        env.get("JWT_ISSUER", "https://localhost/banking-identity"),
        env.get("JWT_AUDIENCE", "banking-api"),
        subject=customer_id, customer_id=customer_id,
        roles=[role], permissions=ALL_PERMISSIONS))
