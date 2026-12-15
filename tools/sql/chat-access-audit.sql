-- Run as database owner in the target database.
-- Supply the actual login as a psql variable: -v chat_role=ROLE
-- This script only reads metadata.
SELECT n.nspname AS schema_name, has_schema_privilege(:'chat_role', n.oid, 'USAGE') AS can_use,
       has_schema_privilege(:'chat_role', n.oid, 'CREATE') AS can_create
FROM pg_namespace n WHERE n.nspname NOT LIKE 'pg_%' AND n.nspname <> 'information_schema';
SELECT n.nspname AS schema_name, c.relname AS table_name,
       has_table_privilege(:'chat_role', c.oid, 'SELECT') AS can_read,
       has_table_privilege(:'chat_role', c.oid, 'INSERT,UPDATE,DELETE') AS can_write
FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
WHERE c.relkind IN ('r','p','v','m','f') AND n.nspname NOT LIKE 'pg_%' AND n.nspname <> 'information_schema'
ORDER BY n.nspname,c.relname;
SELECT rolname, rolsuper, rolcreaterole, rolcreatedb, rolbypassrls
FROM pg_roles WHERE rolname=:'chat_role';
SELECT parent.rolname AS inherited_role FROM pg_auth_members m
JOIN pg_roles child ON child.oid=m.member JOIN pg_roles parent ON parent.oid=m.roleid
WHERE child.rolname=:'chat_role';
