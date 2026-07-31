-- =============================================================================
-- Database-per-service bootstrap.
--
-- One PostgreSQL *instance* runs locally (cheap for a laptop) but each service
-- gets its OWN DATABASE and its OWN LOGIN ROLE with no rights on the others.
-- That enforces "no service reads another service's tables" at the engine level
-- rather than by convention. In production these would be separate clusters.
--
-- Passwords here are DEVELOPMENT-ONLY and intentionally obvious.
-- =============================================================================

\set ON_ERROR_STOP on

-- ---------- Identity -------------------------------------------------------
CREATE ROLE identity_svc  LOGIN PASSWORD 'dev_identity_pwd';
CREATE DATABASE banking_identity OWNER identity_svc;

-- ---------- Customer -------------------------------------------------------
CREATE ROLE customer_svc  LOGIN PASSWORD 'dev_customer_pwd';
CREATE DATABASE banking_customer OWNER customer_svc;

-- ---------- Account + Ledger (single consistency boundary, see ADR-0003) ----
CREATE ROLE ledger_svc    LOGIN PASSWORD 'dev_ledger_pwd';
CREATE DATABASE banking_ledger OWNER ledger_svc;

-- ---------- Notification ---------------------------------------------------
CREATE ROLE notification_svc LOGIN PASSWORD 'dev_notification_pwd';
CREATE DATABASE banking_notification OWNER notification_svc;

-- ---------- Audit ----------------------------------------------------------
CREATE ROLE audit_svc     LOGIN PASSWORD 'dev_audit_pwd';
CREATE DATABASE banking_audit OWNER audit_svc;

-- Revoke the PUBLIC schema free-for-all that PostgreSQL grants by default
-- (PostgreSQL 15+ already restricts this, kept explicit for older images).
REVOKE ALL ON DATABASE banking_identity     FROM PUBLIC;
REVOKE ALL ON DATABASE banking_customer     FROM PUBLIC;
REVOKE ALL ON DATABASE banking_ledger       FROM PUBLIC;
REVOKE ALL ON DATABASE banking_notification FROM PUBLIC;
REVOKE ALL ON DATABASE banking_audit        FROM PUBLIC;
