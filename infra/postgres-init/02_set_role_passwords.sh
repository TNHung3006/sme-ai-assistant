#!/bin/sh
set -eu

# Assign passwords to PostgreSQL runtime roles created by 01_extensions_and_roles.sql.
# Runs automatically during first PostgreSQL container initialization.

APP_RW_PASS="${APP_RW_PASSWORD:-app_rw_change_me}"
AI_CONN_PASS="${AI_CONNECTOR_PASSWORD:-ai_connector_change_me}"

psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<-EOSQL
    ALTER ROLE app_rw_role WITH PASSWORD '${APP_RW_PASS}';
    ALTER ROLE ai_connector WITH PASSWORD '${AI_CONN_PASS}';
EOSQL
