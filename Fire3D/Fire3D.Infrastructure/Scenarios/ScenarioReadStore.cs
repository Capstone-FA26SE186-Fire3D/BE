using Fire3D.Application.Administration;
using Fire3D.Application.Scenarios;
using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fire3D.Application.Scenarios.Commands.ValidateScenarioDraft;

namespace Fire3D.Infrastructure.Scenarios;

public sealed class ScenarioReadStore(Fire3DDbContext db) : IScenarioReadStore
{
    public async Task<IReadOnlyList<ScenarioDraftValidationIssue>> ValidateReferencesAsync(Guid revision,JsonNode state,CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        await using var command=new NpgsqlCommand("SELECT scenario_reference_issues(@revision,@state)::text",(NpgsqlConnection)db.Database.GetDbConnection());
        command.Parameters.AddWithValue("revision",revision);command.Parameters.AddWithValue("state",NpgsqlDbType.Jsonb,state.ToJsonString());
        return JsonSerializer.Deserialize<List<ScenarioDraftValidationIssue>>((string)(await command.ExecuteScalarAsync(ct))!,new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
    public async Task<ScenarioInfrastructureView?> InfrastructureViewAsync(Guid infrastructureId,JsonNode state,CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        await using var command=new NpgsqlCommand("SELECT scenario_infrastructure_view(@id,@state)::text",(NpgsqlConnection)db.Database.GetDbConnection());
        command.Parameters.AddWithValue("id",infrastructureId);command.Parameters.AddWithValue("state",NpgsqlDbType.Jsonb,state.ToJsonString());
        var text=await command.ExecuteScalarAsync(ct) as string;
        if(text is null) return null;
        var node=JsonNode.Parse(text)!;
        return new(node["conflicts"].Deserialize<List<ScenarioDraftValidationIssue>>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!,node["state"]!.DeepClone(),node["status"]!.GetValue<string>());
    }
    public async Task<ScenarioVersionDetailResponse?> GetScenarioVersionAsync(
        Guid versionId, Guid? organizationId, CancellationToken ct)
    {
        var query = db.ScenarioVersions.AsNoTracking().Where(v => v.Id == versionId);
        if (organizationId.HasValue) query = query.Where(v => v.OrganizationId == organizationId.Value);

        var version = await query.Where(v => v.Scenario.Building.IsActive && v.Scenario.Building.DeletedAt == null)
            .SingleOrDefaultAsync(ct);
        if (version is null) return null;

        await db.Database.OpenConnectionAsync(ct);
        await using var snapshotCommand=new NpgsqlCommand("SELECT jsonb_build_object('state',state_snapshot,'rubric',rubric,'objectives',learning_objectives,'instructions',learner_instructions,'infrastructureId',infrastructure_id)::text FROM scenario_versions WHERE id=@id",(NpgsqlConnection)db.Database.GetDbConnection());
        snapshotCommand.Parameters.AddWithValue("id",version.Id);
        var extra=JsonNode.Parse((string)(await snapshotCommand.ExecuteScalarAsync(ct))!)!;
        return new ScenarioVersionDetailResponse(version.Id, version.ScenarioId, version.RevisionId, version.BuildingId,
            version.OrganizationId, version.VersionNumber, version.Name, version.SchemaVersion, version.AlgorithmVersion,
            version.RandomSeed, version.TimeLimitSeconds, version.ReplanIntervalSeconds, version.ScenarioHash,
            new ScenarioVersionConfigurationResponse(
                System.Text.Json.Nodes.JsonNode.Parse(version.SpawnConfig)!,
                System.Text.Json.Nodes.JsonNode.Parse(version.GoalConfig)!,
                System.Text.Json.Nodes.JsonNode.Parse(version.FireSourceConfig)!,
                System.Text.Json.Nodes.JsonNode.Parse(version.NpcConfig)!,
                System.Text.Json.Nodes.JsonNode.Parse(version.BlockedElements)!,
                System.Text.Json.Nodes.JsonNode.Parse(version.RoutingConfig)!,
                System.Text.Json.Nodes.JsonNode.Parse(version.ScoringConfig)!,
                System.Text.Json.Nodes.JsonNode.Parse(version.ModePolicy)!,
                System.Text.Json.Nodes.JsonNode.Parse(version.SafetyThresholds)!),
            version.CreatedAt,extra["state"],extra["rubric"],extra["objectives"],extra["instructions"]?.GetValue<string>(),
            InfrastructureId: extra["infrastructureId"] is JsonValue infrastructure ? infrastructure.GetValue<Guid>() : null);
    }

    public async Task<PageResponse<ScenarioVersionSummaryResponse>?> ListScenarioVersionsAsync(
        Guid scenarioId, Guid? organizationId, int page, int pageSize, CancellationToken ct)
    {
        // Existence, total and page in one round trip: no scenario row means 404.
        var result = await db.Scenarios.AsNoTracking()
            .Where(s => s.Id == scenarioId && s.Building.IsActive && s.Building.DeletedAt == null
                && (!organizationId.HasValue || s.OrganizationId == organizationId.Value))
            .Select(s => new
            {
                Total = s.ScenarioVersions.Count(v => !organizationId.HasValue || v.OrganizationId == organizationId.Value),
                Items = s.ScenarioVersions.Where(v => !organizationId.HasValue || v.OrganizationId == organizationId.Value)
                    .OrderByDescending(v => v.VersionNumber).ThenByDescending(v => v.CreatedAt).ThenBy(v => v.Id)
                    .Skip((page - 1) * pageSize).Take(pageSize)
                    .Select(v => new ScenarioVersionSummaryResponse(v.Id, v.ScenarioId, v.RevisionId, v.BuildingId,
                        v.OrganizationId, v.VersionNumber, v.Name, v.SchemaVersion, v.AlgorithmVersion,
                        v.TimeLimitSeconds, v.ScenarioHash, v.CreatedAt))
                    .ToList()
            })
            .SingleOrDefaultAsync(ct);
        return result is null ? null : new PageResponse<ScenarioVersionSummaryResponse>(result.Items, result.Total, page, pageSize);
    }

    public Task<ScenarioDraftResponse?> GetScenarioDraftAsync(Guid draftId, Guid? organizationId, CancellationToken ct)
    {
        var query = db.ScenarioDrafts.AsNoTracking().Where(d => d.Id == draftId);
        if (organizationId.HasValue) query = query.Where(d => d.OrganizationId == organizationId.Value);
        return query.Where(d => d.Building.IsActive && d.Building.DeletedAt == null)
            .Select(d => new ScenarioDraftResponse(d.Id, d.ScenarioId, d.RevisionId, d.BuildingId,
                d.OrganizationId, d.DraftNumber, d.State, d.Source, d.LastAiRequestId,
                d.CreatedAt, d.UpdatedAt, d.Version, d.InfrastructureId))
            .SingleOrDefaultAsync(ct);
    }

    public Task<ScenarioDetailResponse?> GetScenarioAsync(Guid scenarioId, Guid? organizationId, CancellationToken ct)
    {
        var query = db.Scenarios.AsNoTracking().Where(s => s.Id == scenarioId);
        if (organizationId.HasValue) query = query.Where(s => s.OrganizationId == organizationId.Value);

        return query.Where(s => s.Building.IsActive && s.Building.DeletedAt == null)
            .Select(s => new ScenarioDetailResponse(s.Id, s.BuildingId, s.OrganizationId, s.Name, s.CreatedAt,
                db.ScenarioDrafts.Where(d => d.ScenarioId == s.Id).OrderByDescending(d => d.UpdatedAt).ThenByDescending(d => d.DraftNumber).Select(d => (Guid?)d.Id).FirstOrDefault(),
                db.ScenarioDrafts.Where(d => d.ScenarioId == s.Id).OrderByDescending(d => d.UpdatedAt).ThenByDescending(d => d.DraftNumber).Select(d => (uint?)d.Version).FirstOrDefault(),
                db.ScenarioDrafts.Count(d => d.ScenarioId == s.Id),
                s.ScenarioVersions.OrderByDescending(v => v.VersionNumber).Select(v => (Guid?)v.Id).FirstOrDefault(),
                s.ScenarioVersions.OrderByDescending(v => v.VersionNumber).Select(v => (int?)v.VersionNumber).FirstOrDefault()))
            .SingleOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<ScenarioDraftWorkItem>> ListRecentDraftsAsync(Guid organizationId, int limit, CancellationToken ct) =>
        await db.ScenarioDrafts.AsNoTracking()
            .Where(d => d.OrganizationId == organizationId && d.Scenario.OrganizationId == organizationId && d.Building.OrganizationId == organizationId
                && d.Building.IsActive && d.Building.DeletedAt == null)
            .OrderByDescending(d => d.UpdatedAt).ThenByDescending(d => d.DraftNumber).ThenBy(d => d.Id).Take(limit)
            .Select(d => new ScenarioDraftWorkItem(d.Id, d.DraftNumber, d.RevisionId, d.BuildingId, d.Building.Name, d.ScenarioId, d.Scenario.Name, d.UpdatedAt,
                d.Scenario.ScenarioVersions.OrderByDescending(v => v.VersionNumber).Select(v => (Guid?)v.Id).FirstOrDefault(),
                d.Scenario.ScenarioVersions.OrderByDescending(v => v.VersionNumber).Select(v => (int?)v.VersionNumber).FirstOrDefault()))
            .ToListAsync(ct);

    private sealed record DraftRow(Guid Id, Guid ScenarioId, Guid RevisionId, int DraftNumber, string Source, string? SchemaVersion,
        long Version, Guid CreatedBy, DateTime CreatedAt, DateTime UpdatedAt, Guid? LastEditedById, string? LastEditedByName, string StateKind);

    public async Task<PageResponse<ScenarioDraftSummaryResponse>?> ListScenarioDraftsAsync(Guid scenarioId, Guid? organizationId, int page, int pageSize, CancellationToken ct)
    {
        var scenarioExists = await db.Scenarios.AsNoTracking().AnyAsync(s =>
            s.Id == scenarioId && s.Building.IsActive && s.Building.DeletedAt == null
            && (!organizationId.HasValue || s.OrganizationId == organizationId.Value), ct);
        if (!scenarioExists) return null;
        var drafts = db.ScenarioDrafts.AsNoTracking().Where(d => d.ScenarioId == scenarioId && (!organizationId.HasValue || d.OrganizationId == organizationId.Value));
        var total = await drafts.CountAsync(ct);
        // State is not loaded: only its schemaVersion marker. The last editor is the newest draft audit actor.
        var rows = await db.Database.SqlQuery<DraftRow>($"""
            SELECT d.id AS "Id",d.scenario_id AS "ScenarioId",d.revision_id AS "RevisionId",d.draft_number AS "DraftNumber",d.source AS "Source",
             d.state->>'schemaVersion' AS "SchemaVersion",d.xmin::text::bigint AS "Version",d.created_by AS "CreatedBy",d.created_at AS "CreatedAt",d.updated_at AS "UpdatedAt",
             COALESCE(e.user_id,d.created_by) AS "LastEditedById",COALESCE(NULLIF(btrim(u.full_name),''),u.username) AS "LastEditedByName",
             CASE WHEN d.state->>'schemaVersion' IS NOT NULL THEN 'Versioned' WHEN d.state=jsonb_build_object() THEN 'Uninitialized' ELSE 'Legacy' END AS "StateKind"
            FROM scenario_drafts d
            LEFT JOIN LATERAL(SELECT a.user_id FROM audit_logs a WHERE a.target_entity='ScenarioDraft' AND a.target_id=d.id ORDER BY a.created_at DESC,a.id DESC LIMIT 1) e ON true
            LEFT JOIN users u ON u.id=COALESCE(e.user_id,d.created_by) AND u.deleted_at IS NULL
            WHERE d.scenario_id={scenarioId} AND ({organizationId}::uuid IS NULL OR d.organization_id={organizationId})
            ORDER BY d.updated_at DESC,d.draft_number DESC,d.id OFFSET {(long)(page - 1) * pageSize} LIMIT {pageSize}
            """).ToListAsync(ct);
        return new(rows.Select(r => new ScenarioDraftSummaryResponse(r.Id, r.ScenarioId, r.RevisionId, r.DraftNumber, r.Source, r.SchemaVersion,
            (uint)r.Version, r.CreatedBy, r.CreatedAt, r.UpdatedAt, r.LastEditedById, r.LastEditedByName, r.StateKind)).ToList(), total, page, pageSize);
    }

    public async Task<PageResponse<OrganizationScenarioResponse>> SearchAsync(Guid actorId, string search, int page, int pageSize, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = new NpgsqlCommand("SELECT organization_scenario_search(@actor,@search,@page,@size)::text",
                (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("actor", actorId);
            command.Parameters.AddWithValue("search", search);
            command.Parameters.AddWithValue("page", page);
            command.Parameters.AddWithValue("size", pageSize);
            return JsonSerializer.Deserialize<PageResponse<OrganizationScenarioResponse>>(
                (string)(await command.ExecuteScalarAsync(ct))!, JsonSerializerOptions.Web)!;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    public async Task<PageResponse<ScenarioSummaryResponse>?> ListBuildingScenariosAsync(
        Guid buildingId, Guid? organizationId, int page, int pageSize, CancellationToken ct)
    {
        // Existence, total and page in one round trip: no building row means 404.
        var result = await db.Buildings.AsNoTracking()
            .Where(b => b.Id == buildingId && b.IsActive && b.DeletedAt == null
                && (!organizationId.HasValue || b.OrganizationId == organizationId.Value))
            .Select(b => new
            {
                Total = b.Scenarios.Count(s => !organizationId.HasValue || s.OrganizationId == organizationId.Value),
                Items = b.Scenarios.Where(s => !organizationId.HasValue || s.OrganizationId == organizationId.Value)
                    .OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Id)
                    .Skip((page - 1) * pageSize).Take(pageSize)
                    .Select(s => new ScenarioSummaryResponse(s.Id, s.BuildingId, s.Name, s.CreatedAt))
                    .ToList()
            })
            .SingleOrDefaultAsync(ct);
        return result is null ? null : new PageResponse<ScenarioSummaryResponse>(result.Items, result.Total, page, pageSize);
    }
}
