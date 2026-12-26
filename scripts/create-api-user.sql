-- Creates the database user of the API. Run it once with psql 15 or later, in the Keydral database and as an
-- administrator. The environment variable API_DATABASE_PASSWORD holds the new user's password.
-- The user can't use any tables until the migrate command has run with Database__ApiUser=keydral_api.

\set ON_ERROR_STOP on
\getenv api_password API_DATABASE_PASSWORD

-- Without the password, because a statement that fails ends up in the server log.
CREATE ROLE keydral_api LOGIN;

-- Keep the password out of the server log. Only a superuser may change these settings. On other servers,
-- the password is logged if log_statement is ddl, mod or all.
SELECT count(set_config(name, value, false)) AS log_settings
FROM (VALUES ('log_statement', 'none'), ('log_min_duration_statement', '-1'), ('log_min_error_statement', 'panic')) AS setting (name, value)
WHERE current_setting('is_superuser') = 'on';
ALTER ROLE keydral_api PASSWORD :'api_password';

-- PostgreSQL 14 and earlier let every user create tables here. Only the owner of the database should.
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
SELECT format('GRANT CREATE ON SCHEMA public TO %I', pg_get_userbyid(datdba))
FROM pg_database WHERE datname = current_database() \gexec
