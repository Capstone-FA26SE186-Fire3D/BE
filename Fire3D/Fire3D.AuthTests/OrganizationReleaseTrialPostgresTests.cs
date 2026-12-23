using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fire3D.Application.Scenarios.Commands.PreparePlaytestSession;
using Fire3D.Infrastructure.Releases;
using Fire3D.Infrastructure.Scenarios;
using Microsoft.Extensions.Options;
using Xunit;

namespace Fire3D.AuthTests;

// BE#259 / Mobile#132: the organization's 3D trial reuses the QA-passed ReleasePackage of a saved version. The server selects the
// package (no client id, no fallback), the QR handoff stays one-time and short-lived, and the trial adds no job, seat or learner row.
public sealed partial class AuthIntegrationTests
{
    private sealed record ReleaseTrialFixture(Guid Owner, Guid Building, Guid Scenario, Guid Version, Guid Revision, Guid Run, Guid Artifact, Guid Web, Guid Mobile, Guid Trial);

    private async Task<ReleaseTrialFixture> SeedReleaseTrial(int units = 2, bool blocker = false, string buildTarget = "Android")
    {
        var f = await SeedReadyPackage("ReleasePackage", blocker, buildTarget: buildTarget);
        var building = (Guid)(await ScalarAsync($"SELECT building_id FROM revisions WHERE id='{f.Revision}'"))!;
        var scenario = (Guid)(await ScalarAsync($"SELECT scenario_id FROM scenario_versions WHERE id='{f.Version}'"))!;
        return new(f.Owner, building, scenario, f.Version, f.Revision, f.Run, f.Artifact, await SeedPlaytestFamily(f.Owner), await SeedPlaytestFamily(f.Owner), await SeedTrial(f.Owner, building, units));
    }

    private static PreparePlaytestRequest ReleaseTrial(ReleaseTrialFixture f, string? hash = null) =>
        new(f.Revision, ScenarioVersionId: f.Version, PackageHash: hash, PackageSource: "ReleasePackage");

    [PostgresFact]
    public async Task Org_trial_reuses_the_qa_passed_release_package_through_the_qr_flow_without_extra_jobs()
    {
        var f = await SeedReleaseTrial();
        var packageHash = (string)(await ScalarAsync($"SELECT sha256_hash FROM revision_artifacts WHERE id='{f.Artifact}'"))!;
        // One valid build is one job; asking again with the same input returns the same job.
        await using (var authoring = BuildingContext(testConnection))
            Assert.Equal((Guid)(await ScalarAsync($"SELECT job_id FROM revision_artifacts WHERE id='{f.Artifact}'"))!, (await new ScenarioWriteStore(authoring).BuildAsync(f.Owner, f.Version, new("ReleasePackage", "Android"), "ready-build", default)).Value);
        var before = await CountSideEffects(f.Revision);
        Assert.Equal(1L, before.Jobs);
        await WithPlaytestRuntimeGates(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var store = new PlaytestLifecycle(db, Options.Create(HandoffOptions));

            var ready = (await store.AvailabilityAsync(f.Owner, f.Web, f.Scenario, f.Version, default, "ReleasePackage")).Value!;
            Assert.Equal(("ReleasePackage", true, true), (ready.PackageSource, ready.PackageReady, ready.CanCreate));
            Assert.Equal((true, (string?)null, f.Artifact, packageHash), (ready.ReleasePackage!.Ready, ready.ReleasePackage.Code, ready.ReleasePackage.ArtifactId!.Value, ready.ReleasePackage.PackageHash));
            // FE#325 sends no packageSource: a saved version that has a ReleasePackage build is checked on that build.
            var fe = (await store.AvailabilityAsync(f.Owner, f.Web, f.Scenario, f.Version, default)).Value!;
            Assert.Equal(("ReleasePackage", true, true), (fe.PackageSource, fe.PackageReady, fe.CanCreate));
            // Asking explicitly for the legacy source still checks only PlaytestPackage builds (none here); no fallback either way.
            var legacy = (await store.AvailabilityAsync(f.Owner, f.Web, f.Scenario, f.Version, default, "PlaytestPackage")).Value!;
            Assert.Equal(("PlaytestPackage", false), (legacy.PackageSource, legacy.PackageReady));
            Assert.Contains("PLAYTEST_PACKAGE_REQUIRED", legacy.Blockers); Assert.True(legacy.ReleasePackage!.Ready);
            Assert.Equal("PLAYTEST_PACKAGE_REQUIRED", (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, new(f.Revision, ScenarioVersionId: f.Version, PackageSource: "PlaytestPackage"), "trial-legacy", default)).Error?.Code);
            Assert.Equal("VALIDATION_ERROR", (await store.AvailabilityAsync(f.Owner, f.Web, f.Scenario, f.Version, default, "Latest")).Error?.Code);
            var draft = (Guid)(await ScalarAsync($"SELECT id FROM scenario_drafts WHERE scenario_id='{f.Scenario}'"))!;
            Assert.Equal("VALIDATION_ERROR", (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, new(f.Revision, ScenarioDraftId: draft, PackageSource: "ReleasePackage"), "trial-draft", default)).Error?.Code);
            Assert.Equal("VALIDATION_ERROR", (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f) with { PackageSource = "latest" }, "trial-bad-source", default)).Error?.Code);
            // Bad hash: an expected hash that is not the server-selected package's is refused.
            Assert.Equal("PACKAGE_METADATA_MISMATCH", (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f, new string('b', 64)), "trial-bad-hash", default)).Error?.Code);

            var prepared = await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f, packageHash.ToUpperInvariant()), "trial-prepare", default);
            Assert.True(prepared.IsSuccess, prepared.Error?.Code);
            var id = prepared.Value!.Id;
            Assert.Equal(("ReleasePackage", f.Artifact, f.Run, packageHash), (prepared.Value.PackageSource, prepared.Value.ArtifactId, prepared.Value.ValidationRunId, prepared.Value.PackageHash));
            Assert.Equal(id, (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f, packageHash.ToUpperInvariant()), "trial-prepare", default)).Value!.Id);
            Assert.Equal("ReleasePackage", await ScalarAsync($"SELECT package_kind FROM playtest_package_pins WHERE playtest_id='{id}'"));
            // Evidence: the prepare audit row records the package id and hash.
            Assert.Equal($"{f.Artifact}|{packageHash}|ReleasePackage", await ScalarAsync($"SELECT (new_values->>'artifactId')||'|'||(new_values->>'packageHash')||'|'||(new_values->>'packageSource') FROM audit_logs WHERE target_entity='PlaytestSession' AND target_id='{id}' AND new_values->>'operation'='Prepare'"));
            var state = (await store.GetAsync(f.Owner, f.Web, id, default)).Value!;
            Assert.Equal(("ReleasePackage", f.Artifact, packageHash), (state.Package.PackageSource, state.Package.ArtifactId, state.Package.PackageHash));

            // QR: one-time, five minutes, redeemed only by the same OrganizationUser; reuse from another session is refused.
            var handoff = (await store.CreateHandoffAsync(f.Owner, f.Web, id, "trial-handoff", default)).Value!;
            Assert.True((await store.RedeemHandoffAsync(f.Owner, f.Mobile, new(handoff.Code), default)).IsSuccess);
            Assert.Equal("PLAYTEST_HANDOFF_USED", (await store.RedeemHandoffAsync(f.Owner, f.Web, new(handoff.Code), default)).Error?.Code);
            Assert.Equal("RUNTIME_INCOMPATIBLE", (await store.StartAsync(f.Owner, f.Mobile, id, new("2.0.0"), "trial-start-bad-runtime", default)).Error?.Code);
            Assert.Equal(0, await ScalarAsync($"SELECT playtest_units_used FROM service_entitlements WHERE id='{f.Trial}'"));
            var started = await store.StartAsync(f.Owner, f.Mobile, id, new("1.0.0"), "trial-start", default);
            Assert.True(started.IsSuccess, started.Error?.Code);
            Assert.Equal(("ReleasePackage", f.Artifact, packageHash, "Android"), (started.Value!.PackageSource, started.Value.ArtifactId, started.Value.PackageHash, started.Value.BuildTarget));
            Assert.Contains("\"package_source\":\"ReleasePackage\"", System.Text.Encoding.UTF8.GetString(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(started.Value.LaunchGrant.Split('.')[1])));
            Assert.Equal(started.Value.LaunchGrant, (await store.StartAsync(f.Owner, f.Mobile, id, new("1.0.0"), "trial-start", default)).Value!.LaunchGrant);
            var reissued = await store.ReissueGrantAsync(f.Owner, f.Mobile, id, "trial-reissue", default);
            Assert.True(reissued.IsSuccess, reissued.Error?.Code);
            Assert.Equal(("ReleasePackage", f.Artifact, packageHash, started.Value.ManifestHash, 2),
                (reissued.Value!.PackageSource, reissued.Value.ArtifactId, reissued.Value.PackageHash, reissued.Value.ManifestHash, reissued.Value.Generation));
            Assert.Contains("\"package_source\":\"ReleasePackage\"", System.Text.Encoding.UTF8.GetString(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(reissued.Value.LaunchGrant.Split('.')[1])));
            Assert.Equal(reissued.Value.LaunchGrant, (await store.ReissueGrantAsync(f.Owner, f.Mobile, id, "trial-reissue", default)).Value!.LaunchGrant);
            Assert.Equal(1, await ScalarAsync($"SELECT playtest_units_used FROM service_entitlements WHERE id='{f.Trial}'"));
        });
        var after = await CountSideEffects(f.Revision);
        // 0 extra jobs, one playtest, one Trial unit (the existing start policy), nothing on the learner side and no release.
        Assert.Equal((before.Jobs, before.Playtests + 1, before.TrialUnits + 1, before.LearnerSessions, before.Preparations, before.Seats, before.Results, before.Releases),
            (after.Jobs, after.Playtests, after.TrialUnits, after.LearnerSessions, after.Preparations, after.Seats, after.Results, after.Releases));
        Assert.Equal("Succeeded", await ScalarAsync($"SELECT status::text FROM processing_jobs WHERE id=(SELECT job_id FROM revision_artifacts WHERE id='{f.Artifact}')"));
    }

    [PostgresFact]
    public async Task Org_trial_only_selects_android_packages()
    {
        var f = await SeedReleaseTrial(buildTarget: "Windows");
        await WithPlaytestRuntimeGates(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var store = new PlaytestLifecycle(db, Options.Create(HandoffOptions));
            var availability = (await store.AvailabilityAsync(f.Owner, f.Web, f.Scenario, f.Version, default, "ReleasePackage")).Value!;
            Assert.False(availability.CanCreate);
            Assert.Equal("PLAYTEST_PACKAGE_REQUIRED", availability.ReleasePackage!.Code);
            Assert.Equal("PLAYTEST_PACKAGE_REQUIRED", (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f), "windows-only", default)).Error?.Code);
            Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM playtest_sessions WHERE revision_id='{f.Revision}'"));

            var android = await BuildPackage(f.Owner, f.Version, "ReleasePackage", "Android");
            await BuildPackage(f.Owner, f.Version, "ReleasePackage", "WebGL");
            var ready = (await store.AvailabilityAsync(f.Owner, f.Web, f.Scenario, f.Version, default)).Value!;
            Assert.Equal((true, android.Artifact, "Android"), (ready.CanCreate, ready.ReleasePackage!.ArtifactId, ready.ReleasePackage.BuildTarget));
            var trial = await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f), "android-only", default);
            Assert.True(trial.IsSuccess, trial.Error?.Code);
            Assert.Equal((android.Artifact, "Android"), (trial.Value!.ArtifactId, trial.Value.BuildTarget));
        });
    }

    [PostgresFact]
    public async Task Org_trial_refuses_failed_qa_rebuilt_old_and_geometry_stale_packages_without_fallback()
    {
        var failed = await SeedReleaseTrial(blocker: true);
        var f = await SeedReleaseTrial(units: 3);
        await WithPlaytestRuntimeGates(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var store = new PlaytestLifecycle(db, Options.Create(HandoffOptions));
            // Failed QA: the build exists but is never trialled.
            Assert.Equal("PLAYTEST_PACKAGE_QA_NOT_PASSED", (await store.PrepareAsync(failed.Owner, failed.Web, failed.Building, failed.Scenario, ReleaseTrial(failed), "qa-failed", default)).Error?.Code);
            Assert.Equal(new[] { "PLAYTEST_PACKAGE_QA_NOT_PASSED" }, (await store.AvailabilityAsync(failed.Owner, failed.Web, failed.Scenario, failed.Version, default, "ReleasePackage")).Value!.Blockers);
            // FE#325 (no packageSource) gets the same refusal: a version with a ReleasePackage build never falls back to PlaytestPackage.
            Assert.Equal("PLAYTEST_PACKAGE_QA_NOT_PASSED", (await store.PrepareAsync(failed.Owner, failed.Web, failed.Building, failed.Scenario, new(failed.Revision, ScenarioVersionId: failed.Version), "qa-failed-fe", default)).Error?.Code);
            Assert.Equal(new[] { "PLAYTEST_PACKAGE_QA_NOT_PASSED" }, (await store.AvailabilityAsync(failed.Owner, failed.Web, failed.Scenario, failed.Version, default)).Value!.Blockers);

            var old = (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f), "old-pin", default)).Value!;
            Assert.Equal(f.Artifact, old.ArtifactId);
            // A rebuild that passes QA becomes the version's package: the old pin cannot start and no Trial unit is used.
            var rebuilt = await BuildPackage(f.Owner, f.Version, "ReleasePackage", "Android", rebuild: true);
            Assert.Equal("PLAYTEST_PACKAGE_STALE", (await store.StartAsync(f.Owner, f.Web, old.Id, new("1.0.0"), "old-start", default)).Error?.Code);
            Assert.Equal(0, await ScalarAsync($"SELECT playtest_units_used FROM service_entitlements WHERE id='{f.Trial}'"));
            var renewed = (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f), "new-pin", default)).Value!;
            Assert.Equal((rebuilt.Artifact, rebuilt.Run), (renewed.ArtifactId, renewed.ValidationRunId));
            Assert.NotEqual(old.PackageHash, renewed.PackageHash);
            // The newest build failed QA: no fallback to the older passing build, and the pinned one cannot start either.
            await BuildPackage(f.Owner, f.Version, "ReleasePackage", "Android", blocker: true, rebuild: true);
            Assert.Equal("PLAYTEST_PACKAGE_QA_NOT_PASSED", (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f), "after-failed", default)).Error?.Code);
            Assert.Equal("PLAYTEST_PACKAGE_QA_NOT_PASSED", (await store.StartAsync(f.Owner, f.Web, renewed.Id, new("1.0.0"), "renewed-start", default)).Error?.Code);
            Assert.Equal(0, await ScalarAsync($"SELECT playtest_units_used FROM service_entitlements WHERE id='{f.Trial}'"));
        });

        // Changed shared IFC: the revision's Geometry is accepted again after the package was built from the earlier one.
        var g = await SeedReleaseTrial();
        await SeedMapGeometry(g.Revision);
        await WithPlaytestRuntimeGates(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var store = new PlaytestLifecycle(db, Options.Create(HandoffOptions));
            Assert.Equal("PLAYTEST_PACKAGE_STALE", (await store.PrepareAsync(g.Owner, g.Web, g.Building, g.Scenario, ReleaseTrial(g), "stale-geometry", default)).Error?.Code);
            var availability = (await store.AvailabilityAsync(g.Owner, g.Web, g.Scenario, g.Version, default, "ReleasePackage")).Value!;
            Assert.Equal(("PLAYTEST_PACKAGE_STALE", false), (availability.ReleasePackage!.Code, availability.CanCreate));
            Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM playtest_sessions WHERE revision_id='{g.Revision}'"));
        });
    }

    [PostgresFact]
    public async Task Org_trial_uses_exactly_the_released_package_and_refuses_a_revoked_release()
    {
        var f = await SeedReleaseTrial();
        var input = await ApproveRelease((f.Owner, f.Revision, f.Version, f.Run, f.Artifact));
        await WithReleaseRuntime(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            Assert.True((await new ReleaseWriteStore(db, TimeProvider.System).BuildAsync(f.Owner, null, input, default, "trial-release", f.Web)).IsSuccess);
        });
        var released = (Guid)(await ScalarAsync($"SELECT candidate_artifact_id FROM release_packages p JOIN releases r ON r.id=p.release_id WHERE r.scenario_version_id='{f.Version}'"))!;
        Assert.Equal(f.Artifact, released);
        // A newer build after the release does not replace the package learners receive: the trial keeps the released one.
        await BuildPackage(f.Owner, f.Version, "ReleasePackage", "Android", rebuild: true);
        await WithPlaytestRuntimeGates(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var store = new PlaytestLifecycle(db, Options.Create(HandoffOptions));
            var prepared = (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f), "released", default)).Value!;
            Assert.Equal((released, (string)(await ScalarAsync($"SELECT checksum_sha256 FROM release_packages WHERE candidate_artifact_id='{released}'"))!), (prepared.ArtifactId, prepared.PackageHash));
            Assert.Equal(released, (await store.AvailabilityAsync(f.Owner, f.Web, f.Scenario, f.Version, default, "ReleasePackage")).Value!.ReleasePackage!.ArtifactId);
            await ExecuteAsync($"UPDATE releases SET status='Revoked',revoked_at=now(),revoked_by='{f.Owner}',revoked_reason='fixture' WHERE scenario_version_id='{f.Version}'");
            Assert.Equal("PLAYTEST_PACKAGE_REVOKED", (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f), "revoked", default)).Error?.Code);
            Assert.Equal("PLAYTEST_PACKAGE_REVOKED", (await store.StartAsync(f.Owner, f.Web, prepared.Id, new("1.0.0"), "revoked-start", default)).Error?.Code);
        });
    }

    [PostgresFact]
    public async Task Org_trial_rechecks_role_tenant_rights_and_qr_codes()
    {
        var f = await SeedReleaseTrial();
        var org = (Guid)(await ScalarAsync($"SELECT organization_id FROM buildings WHERE id='{f.Building}'"))!;
        var trainee = await SeedRoleUser("Trainee");
        var expert = await SeedRoleUser("FireSafetyExpert");
        var stranger = await SeedAiTenant();
        var colleague = await SeedRoleUser("OrganizationUser", org);
        var adminFamily = await SeedPlaytestFamily(adminId);
        await WithPlaytestRuntimeGates(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var store = new PlaytestLifecycle(db, Options.Create(HandoffOptions));
            Assert.Equal("FORBIDDEN", (await store.PrepareAsync(adminId, adminFamily, f.Building, f.Scenario, ReleaseTrial(f), "admin", default)).Error?.Code);
            Assert.Equal("FORBIDDEN", (await store.PrepareAsync(trainee.User, trainee.Family, f.Building, f.Scenario, ReleaseTrial(f), "trainee", default)).Error?.Code);
            Assert.Equal("FORBIDDEN", (await store.PrepareAsync(expert.User, expert.Family, f.Building, f.Scenario, ReleaseTrial(f), "expert", default)).Error?.Code);
            Assert.Equal("NOT_FOUND", (await store.PrepareAsync(stranger.User, stranger.Family, f.Building, f.Scenario, ReleaseTrial(f), "stranger", default)).Error?.Code);
            Assert.Equal("FORBIDDEN", (await store.AvailabilityAsync(trainee.User, trainee.Family, f.Scenario, f.Version, default, "ReleasePackage")).Error?.Code);

            var prepared = (await store.PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f), "rights", default)).Value!;
            // A colleague in the same organization cannot take over another user's trial or its code.
            var code = (await store.CreateHandoffAsync(f.Owner, f.Web, prepared.Id, "rights-code", default)).Value!.Code;
            Assert.Equal("PLAYTEST_HANDOFF_INVALID", (await store.RedeemHandoffAsync(colleague.User, colleague.Family, new(code), default)).Error?.Code);
            Assert.Equal("NOT_FOUND", (await store.StartAsync(colleague.User, colleague.Family, prepared.Id, new("1.0.0"), "colleague", default)).Error?.Code);
            // Expired code: five minutes after issue it is refused; a fresh code works.
            await ExecuteAsync($"UPDATE playtest_handoffs SET created_at=created_at-interval '10 minutes',expires_at=expires_at-interval '10 minutes' WHERE playtest_id='{prepared.Id}'");
            Assert.Equal("PLAYTEST_HANDOFF_EXPIRED", (await store.RedeemHandoffAsync(f.Owner, f.Mobile, new(code), default)).Error?.Code);
            var fresh = (await store.CreateHandoffAsync(f.Owner, f.Web, prepared.Id, "rights-code-2", default)).Value!.Code;
            // Lost rights on redeem: organization deactivated (404), then user deactivated (401); nothing is bound or consumed.
            await ExecuteAsync($"UPDATE organizations SET is_active=false WHERE id='{org}'");
            Assert.Equal("NOT_FOUND", (await store.RedeemHandoffAsync(f.Owner, f.Mobile, new(fresh), default)).Error?.Code);
            Assert.Equal("NOT_FOUND", (await store.StartAsync(f.Owner, f.Web, prepared.Id, new("1.0.0"), "org-off", default)).Error?.Code);
            await ExecuteAsync($"UPDATE organizations SET is_active=true WHERE id='{org}'; UPDATE users SET is_active=false WHERE id='{f.Owner}'");
            Assert.Equal("UNAUTHORIZED", (await store.RedeemHandoffAsync(f.Owner, f.Mobile, new(fresh), default)).Error?.Code);
            Assert.Equal("UNAUTHORIZED", (await store.StartAsync(f.Owner, f.Web, prepared.Id, new("1.0.0"), "user-off", default)).Error?.Code);
            Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM playtest_runtime_state WHERE playtest_id='{prepared.Id}' AND bound_family IS NOT NULL"));
            Assert.Equal(0, await ScalarAsync($"SELECT playtest_units_used FROM service_entitlements WHERE id='{f.Trial}'"));
        });
    }

    [PostgresFact]
    public async Task Org_trial_HTTP_direct_calls_check_role_and_package_source()
    {
        var prepareBody = new { revisionId = Guid.NewGuid(), scenarioVersionId = Guid.NewGuid(), packageSource = "ReleasePackage" };
        var anonymous = factory!.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync($"/api/scenarios/{Guid.NewGuid()}/playtests", prepareBody)).StatusCode);
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new("Bearer", (await LoginAsync()).AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync($"/api/scenarios/{Guid.NewGuid()}/playtests", prepareBody)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync($"/api/scenarios/{Guid.NewGuid()}/playtest-availability?packageSource=ReleasePackage")).StatusCode);
        using var trainee = await RoleClient("Trainee");
        Assert.Equal(HttpStatusCode.Forbidden, (await trainee.PostAsJsonAsync($"/api/scenarios/{Guid.NewGuid()}/playtests", prepareBody)).StatusCode);
        var tenant = await SeedAiTenant();
        using var org = await RoleClient("OrganizationUser", tenant.Org);
        var bad = new HttpRequestMessage(HttpMethod.Post, $"/api/scenarios/{Guid.NewGuid()}/playtests") { Content = JsonContent.Create(prepareBody with { packageSource = "Latest" }) };
        bad.Headers.Add("Idempotency-Key", "http-bad-source");
        var refused = await org.SendAsync(bad);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("packageSource", (await refused.Content.ReadFromJsonAsync<JsonObject>())!["errors"]!.ToJsonString());
        var availability = await org.GetAsync($"/api/scenarios/{Guid.NewGuid()}/playtest-availability?packageSource=Latest");
        Assert.Equal(HttpStatusCode.BadRequest, availability.StatusCode);
        var unknown = new HttpRequestMessage(HttpMethod.Post, $"/api/scenarios/{Guid.NewGuid()}/playtests") { Content = JsonContent.Create(prepareBody) };
        unknown.Headers.Add("Idempotency-Key", "http-unknown");
        Assert.Equal(HttpStatusCode.NotFound, (await org.SendAsync(unknown)).StatusCode);
    }
}
