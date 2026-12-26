-- Creates the database user of the API. Run it once with psql 15 or later, in the Keydral database and as an
-- administrator. The environment variable API_DATABASE_PASSWORD holds the new user's password.
-- The user can't use any tables until the migrate command has run with Database__ApiUser=keydral_api.

\set ON_ERROR_STOP on
\getenv api_password API_DATABASE_PASSWORD

CREATE ROLE keydral_api LOGIN PASSWORD :'api_password';

-- PostgreSQL 14 and earlier let every user create tables here. Only the owner of the database should.
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
SELECT format('GRANT CREATE ON SCHEMA public TO %I', pg_get_userbyid(datdba))
FROM pg_database WHERE datname = current_database() \gexec
