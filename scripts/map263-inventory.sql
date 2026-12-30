-- One result per IFC revision and accepted attempt, including incompatible versions.
-- Pure SELECT. Use a read-only inventory login with visibility across the intended
-- organizations. SQL cannot verify the actual bytes or storage permissions.
WITH accepted AS MATERIALIZED (
    SELECT revision_id, public.accepted_geometry_attempt(revision_id) AS attempt_id
    FROM (SELECT DISTINCT revision_id FROM public.scenario_versions) versions
), inputs AS MATERIALIZED (
    SELECT a.*, j.id AS job_id, glb.id AS glb_id, glb.sha256_hash AS glb_sha256,
           gm.id AS preview_id, legacy.id AS legacy_id,
           CASE
             WHEN a.attempt_id IS NULL THEN 'NO_ACCEPTED_GEOMETRY'
             WHEN glb.id IS NULL OR glb.sha256_hash IS NULL THEN 'GLB_UNAVAILABLE'
             WHEN src.id IS NULL OR src.upload_verified_at IS NULL OR src.source_etag IS NULL
                  OR src.sha256_hash IS NULL THEN 'SOURCE_UNAVAILABLE'
             WHEN legacy.id IS NOT NULL THEN 'LEGACY_MAP_EXISTS'
             WHEN gm.id IS NOT NULL THEN
               CASE WHEN gm.job_id=j.id AND gm.revision_id=a.revision_id AND gm.geometry_artifact_id=glb.id
                    AND gm.object_key='worker-output/'||r.organization_id||'/'||j.id||'/'||a.attempt_id||'/map2d.json'
                    THEN 'EXISTS' ELSE 'OUTPUT_CONFLICT' END
             WHEN glb.metadata IS NULL OR NOT EXISTS (
                 SELECT FROM public.revision_artifacts m WHERE m.job_id=j.id AND m.attempt_id=a.attempt_id
                   AND m.revision_id=a.revision_id AND m.artifact_type='building_metadata'
             ) THEN 'METADATA_UNAVAILABLE'
             ELSE 'MISSING'
           END AS map_state
    FROM accepted a
    LEFT JOIN public.revisions r ON r.id=a.revision_id
    LEFT JOIN public.processing_job_attempts pa ON pa.id=a.attempt_id
    LEFT JOIN public.processing_jobs j ON j.id=pa.processing_job_id AND j.current_attempt_id=a.attempt_id
    LEFT JOIN public.source_documents src ON src.id=j.source_document_id AND src.revision_id=a.revision_id
    LEFT JOIN public.geometry_preview_maps gm ON gm.attempt_id=a.attempt_id
    LEFT JOIN LATERAL (
        SELECT x.id, x.sha256_hash, x.metadata FROM public.revision_artifacts x
        WHERE x.job_id=j.id AND x.attempt_id=a.attempt_id AND x.revision_id=a.revision_id
          AND x.artifact_type='preview_glb'
        ORDER BY x.created_at DESC, x.id DESC LIMIT 1
    ) glb ON true
    LEFT JOIN LATERAL (
        SELECT x.id FROM public.revision_artifacts x
        WHERE x.attempt_id=a.attempt_id AND x.artifact_type='floor_map'
        ORDER BY x.created_at DESC, x.id DESC LIMIT 1
    ) legacy ON true
), details AS (
    SELECT i.*, v.id AS version_id, v.version_number, v.scenario_id, b.id AS building_id,
           b.name AS building_name, b.organization_id,
           CASE
             WHEN b.id IS NULL OR b.is_active IS NOT TRUE OR b.deleted_at IS NOT NULL
               OR org.is_active IS NOT TRUE OR org.deleted_at IS NOT NULL THEN 'INACTIVE'
             WHEN r.building_id IS DISTINCT FROM b.id OR r.organization_id IS DISTINCT FROM b.organization_id
               THEN 'SCOPE_MISMATCH'
             WHEN v.state_snapshot IS NULL THEN 'UNSAVED'
             WHEN i.glb_id IS NULL OR i.glb_sha256 IS NULL THEN 'NO_GLB'
             WHEN v.state_snapshot#>>'{geometry,artifactId}' IS NULL
               OR v.state_snapshot#>>'{geometry,sha256Hash}' IS NULL THEN 'UNPINNED'
             WHEN v.state_snapshot#>>'{geometry,artifactId}' IS DISTINCT FROM i.glb_id::text
               OR v.state_snapshot#>>'{geometry,sha256Hash}' IS DISTINCT FROM i.glb_sha256 THEN 'INCOMPATIBLE'
             ELSE 'MATCH'
           END AS pin_state
    FROM public.scenario_versions v
    JOIN inputs i ON i.revision_id IS NOT DISTINCT FROM v.revision_id
    LEFT JOIN public.revisions r ON r.id=v.revision_id
    LEFT JOIN public.scenarios s ON s.id=v.scenario_id
    LEFT JOIN public.buildings b ON b.id=s.building_id
    LEFT JOIN public.organizations org ON org.id=b.organization_id
)
SELECT revision_id, attempt_id, job_id, glb_id, glb_sha256, preview_id, legacy_id, map_state,
       count(*) AS total_versions, count(*) FILTER (WHERE pin_state='MATCH') AS compatible_versions,
       map_state='MISSING' AND bool_or(pin_state='MATCH') AS eligible,
       jsonb_agg(jsonb_build_object('organizationId',organization_id,'buildingId',building_id,
         'building',building_name,'scenarioId',scenario_id,'versionId',version_id,
         'number',version_number,'status',pin_state) ORDER BY scenario_id,version_number,version_id) AS versions
FROM details
GROUP BY revision_id, attempt_id, job_id, glb_id, glb_sha256, preview_id, legacy_id, map_state
ORDER BY eligible DESC, revision_id, attempt_id;
