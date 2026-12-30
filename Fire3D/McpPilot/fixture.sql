-- Synthetic subset only. Run in the disposable pilot cluster, never as an API migration.
begin;
create schema pilot;
alter role pilot_reader set lock_timeout = '1500ms';
alter role pilot_reader set default_transaction_read_only = on;
set local search_path = pilot, pg_catalog;
create table organizations (id uuid primary key, is_active boolean default true, deleted_at timestamptz);
create table users (id uuid primary key, organization_id uuid references organizations,
    role text default 'OrganizationUser', is_active boolean default true, deleted_at timestamptz);
create table buildings (id uuid primary key, organization_id uuid references organizations,
    building_type varchar(64), total_floors int, updated_at timestamptz default now(),
    is_active boolean default true, deleted_at timestamptz, facility_head_phone text);
create table revisions (id uuid primary key, organization_id uuid references organizations,
    building_id uuid references buildings, updated_at timestamptz default now());
-- Simulates trusted backend admission. The reader cannot issue or modify scopes.
create table scopes (request_id uuid primary key, admission uuid not null unique default gen_random_uuid(),
    actor_id uuid references users, organization_id uuid,
    building_id uuid, revision_id uuid, building_stamp timestamptz, revision_stamp timestamptz,
    expires_at timestamptz default now() + interval '5 minutes');

insert into organizations(id) values ('00000000-0000-0000-0000-000000000001'), ('00000000-0000-0000-0000-000000000002');
insert into users(id,organization_id) select gen_random_uuid(),id from organizations;
insert into buildings(id,organization_id,building_type,total_floors,facility_head_phone)
    select gen_random_uuid(),id,'School',5,'PRIVATE' from organizations where right(id::text,1)='1'
    union all select gen_random_uuid(),id,'Apartment',8,'PRIVATE' from organizations where right(id::text,1)='2';
insert into revisions(id,organization_id,building_id) select gen_random_uuid(),organization_id,id from buildings;
insert into scopes(request_id,actor_id,organization_id,building_id,revision_id,building_stamp,revision_stamp)
    select gen_random_uuid(),u.id,u.organization_id,b.id,r.id,b.updated_at,r.updated_at
    from users u join buildings b using(organization_id) join revisions r on r.building_id=b.id;

create function summary(ticket uuid, req uuid, building uuid, revision uuid) returns jsonb
language plpgsql volatile security definer set search_path=pg_catalog as $$
declare result jsonb;
begin
    -- Wait before taking the authorization snapshot. A STABLE function would
    -- keep the outer statement's pre-wait snapshot even at READ COMMITTED.
    lock table pilot.scopes, pilot.users, pilot.organizations, pilot.buildings, pilot.revisions in access share mode;
    select case when s.building_stamp is distinct from b.updated_at or s.revision_stamp is distinct from r.updated_at
        then jsonb_build_object('error','AI_CONTEXT_STALE')
        else jsonb_build_object('source','building.declared','buildingId', b.id, 'revisionId', r.id,
            'buildingType', b.building_type, 'totalFloors', b.total_floors, 'updatedAt', b.updated_at) end
    into result
    from pilot.scopes s
    join pilot.users u on u.id=s.actor_id and u.organization_id=s.organization_id
    join pilot.organizations o on o.id=s.organization_id
    join pilot.buildings b on b.id=s.building_id and b.organization_id=o.id
    join pilot.revisions r on r.id=s.revision_id and r.building_id=b.id and r.organization_id=o.id
    where s.request_id=req and s.admission=ticket and s.building_id=building and s.revision_id=revision
      and s.expires_at > clock_timestamp()
      and u.role='OrganizationUser' and u.is_active and u.deleted_at is null
      and o.is_active and o.deleted_at is null and b.is_active and b.deleted_at is null;
    return result;
end;
$$;
revoke all on function summary(uuid,uuid,uuid,uuid) from public;
grant usage on schema pilot to pilot_reader;
grant execute on function summary(uuid,uuid,uuid,uuid) to pilot_reader;
commit;
