CREATE TEMP TABLE review268(
 item_id uuid PRIMARY KEY,code text UNIQUE NOT NULL,active boolean NOT NULL,revision bigint NOT NULL,
 version_id uuid,version_number integer,payload_hash text,hours text,previous_category text,
 category_code text,family text
) ON COMMIT DROP;
