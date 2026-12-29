CREATE TEMP TABLE review268(
 item_id uuid PRIMARY KEY,code text UNIQUE NOT NULL,active boolean NOT NULL,revision bigint NOT NULL,
 version_id uuid,version_number integer,payload_hash text,hours text,previous_category text,
 category_code text,family text
) ON COMMIT DROP;

-- Supplied separately by the reviewer. One row per baseline or new assignment.
CREATE TEMP TABLE approved268(
 item_id uuid PRIMARY KEY,code text UNIQUE NOT NULL,version_id uuid UNIQUE NOT NULL,
 payload_hash text NOT NULL,hours text NOT NULL CHECK(hours IN ('InHours','OffHours')),
 category_code text NOT NULL,family text
) ON COMMIT DROP;
