using System.Text.Json;
using Fire3D.Application.Authentication;
using Fire3D.Application.Scenarios.Commands.PreparePlaytestSession;
namespace Fire3D.Application.Scenarios;
/// <summary>PackageSource: PlaytestPackage or ReleasePackage (BE#259). ArtifactId and PackageHash are the evidence of the pinned package.</summary>
public sealed record PlaytestPreparation(Guid Id,Guid ScenarioVersionId,Guid ArtifactId,Guid ValidationRunId,string PackageHash,string ManifestHash,string BuildTarget,string PackageSource="PlaytestPackage");
public sealed record StartPlaytestRequest(string RuntimeVersion);
/// <summary>Launch grant (five minutes). Generation increases on each reissue; only the current generation can confirm launch.</summary>
public sealed record PlaytestLaunch(Guid PlaytestId,Guid ActorId,Guid FamilyId,Guid ScenarioVersionId,Guid ArtifactId,Guid ValidationRunId,
 string PackageHash,string ManifestHash,string BuildTarget,string PackageKey,string ManifestKey,string ProtocolVersion,string ManifestSchemaVersion,
 string RuntimeVersion,DateTime IssuedAt,DateTime ExpiresAt,string LaunchGrant="",int Generation=1,string PackageSource="PlaytestPackage");
public sealed record PlaytestPackageView(Guid ArtifactId,Guid ManifestArtifactId,Guid ValidationRunId,string PackageHash,string ManifestHash,
 string BuildTarget,string ProtocolVersion,string ManifestSchemaVersion,string PackageSource="PlaytestPackage");
public sealed record PlaytestGrantView(int Generation,DateTime IssuedAt,DateTime ExpiresAt);
/// <summary>CanIssueHandoff: a new Mobile handoff code may be created (status Created); redeeming it moves the binding to that device.</summary>
public sealed record PlaytestRecoveryView(bool CanStart,bool CanReissueGrant,bool CanSync,bool CanCancel,bool CanIssueHandoff=false);
/// <summary>
/// Status: Created → Launching (start, Trial consumed once) → Running (runtime confirmed) → Completed | Cancelled.
/// LaunchSession tells whether the calling session is the one allowed to start/launch/sync. Family IDs are never returned.
/// </summary>
public sealed record PlaytestStatusResponse(Guid Id,Guid BuildingId,Guid RevisionId,Guid ScenarioVersionId,string Status,DateTime CreatedAt,
 DateTime? StartedAt,DateTime? EndedAt,string? RuntimeVersion,PlaytestPackageView Package,PlaytestGrantView? Grant,DateTime? LaunchedAt,
 DateTime? LastHeartbeatAt,long AcknowledgedSequence,bool BoundToMobile,bool LaunchSession,DateTime? OpenHandoffExpiresAt,
 PlaytestRecoveryView Recovery,PlaytestCompletionView? Completion,Guid? OpenHandoffId=null,PlaytestRejectedEvents? RejectedEvents=null);
/// <summary>
/// BE#120: runtime events the backend refused (stored, never scored): EVENT_TYPE_UNSUPPORTED (type not declared by the pinned
/// runtime capabilities) or EVENT_PAYLOAD_INVALID (payload fails the event schema). Recent lists the newest 20 by sequence.
/// </summary>
public sealed record PlaytestRejectedEvents(long Total,IReadOnlyDictionary<string,long> ByCode,IReadOnlyList<PlaytestRejectedEvent> Recent);
public sealed record PlaytestRejectedEvent(Guid EventId,long Sequence,string Type,string Code,DateTime ReceivedAt);
/// <summary>Stored once at completion. Summary is the object the runtime sent (opaque to the backend, never scored here).</summary>
public sealed record PlaytestCompletionView(long LastEventSequence,JsonElement Summary,DateTime CompletedAt,string CompletionHash);
/// <summary>One of the caller's playtests; open it with GET /api/playtests/{id}.</summary>
public sealed record PlaytestSummary(Guid Id,Guid ScenarioVersionId,int VersionNumber,Guid RevisionId,string Status,DateTime CreatedAt,
 DateTime? StartedAt,DateTime? EndedAt,bool BoundToMobile);
public sealed record PlaytestPage(IReadOnlyList<PlaytestSummary> Items,int Total,int Page,int PageSize);
/// <summary>Kind: Paid (current paid Building service), Trial (Trial entitlement in its window) or None; TrialUnitsRemaining only for Trial.</summary>
public sealed record PlaytestEntitlementView(string Kind,DateTime? EndsAt,int? TrialUnitsRemaining);
/// <summary>
/// Advisory pre-check before preparing a playtest; start still rechecks everything. Blockers (stable codes):
/// PLAYTEST_LAUNCH_UNAVAILABLE (launch signing not configured), PLAYTEST_HANDOFF_UNAVAILABLE (Mobile handoff not configured),
/// PLAYTEST_ENTITLEMENT_REQUIRED (no paid service and no Trial unit left), PLAYTEST_PACKAGE_REQUIRED (the version has no
/// accepted playtest package; only when scenarioVersionId is given). CanCreate is true when there is no blocker.
/// BE#259: PackageSource (query packageSource) decides which package PackageReady and the package blocker describe. With
/// ReleasePackage the blocker is the code prepare would answer: PLAYTEST_PACKAGE_REQUIRED, PLAYTEST_PACKAGE_QA_NOT_PASSED,
/// PLAYTEST_PACKAGE_STALE, PLAYTEST_PACKAGE_MISMATCH, PLAYTEST_PACKAGE_REVOKED or PACKAGE_METADATA_MISMATCH. ReleasePackage is
/// reported for every saved version, whatever PackageSource is.
/// </summary>
public sealed record PlaytestAvailability(bool LaunchEnabled,bool HandoffEnabled,PlaytestEntitlementView Entitlement,Guid? ScenarioVersionId,
 bool? PackageReady,IReadOnlyList<string> Blockers,bool CanCreate,string PackageSource="PlaytestPackage",PlaytestReleasePackageView? ReleasePackage=null);
/// <summary>The ReleasePackage a 3D trial of this saved version would pin (BE#259). Code is null when Ready.</summary>
public sealed record PlaytestReleasePackageView(bool Ready,string? Code,Guid? ArtifactId,Guid? ValidationRunId,string? PackageHash,string? ManifestHash,
 string? BuildTarget,Guid? ReleaseId);
/// <summary>QR content is DeepLink (configured base URL + code). Code is shown once per key and never logged.</summary>
public sealed record PlaytestHandoffResponse(Guid HandoffId,Guid PlaytestId,string Code,string DeepLink,DateTime ExpiresAt);
public sealed record RedeemPlaytestHandoffRequest(string Code);
public sealed record LaunchedPlaytestRequest(int Generation);
public sealed record PlaytestEvent(Guid EventId,long Sequence,string SchemaVersion,string Type,DateTimeOffset? OccurredAt,JsonElement Payload);
public sealed record PlaytestEventsRequest(IReadOnlyList<PlaytestEvent> Events);
/// <summary>Same allow-list as learner events: core events or events declared by the pinned runtime; rejected events keep their sequence.</summary>
public sealed record PlaytestEventConflict(Guid EventId,string Code);
public sealed record SequenceRange(long From,long To);
/// <summary>AcknowledgedSequence is the highest N with events 1..N stored; MissingRanges lists gaps below the highest received sequence.</summary>
public sealed record PlaytestEventsResponse(IReadOnlyList<Guid> Accepted,IReadOnlyList<Guid> Duplicates,IReadOnlyList<PlaytestEventConflict> Conflicts,
 long AcknowledgedSequence,IReadOnlyList<SequenceRange> MissingRanges);
public sealed record CompletePlaytestRequest(long LastEventSequence,JsonElement? Summary=null);
public sealed record PlaytestHeartbeatResponse(DateTime ServerTime,string Status);
public sealed class PlaytestOptions
{
 public bool Enabled {get;set;}
 public string SigningKey {get;set;}="";
 public string Issuer {get;set;}="FET3D.Playtest";
 public string Audience {get;set;}="FET3D.Runtime.Playtest";
 /// <summary>Base64 32-byte AES key used only to replay a lost handoff create response within its five-minute TTL.</summary>
 public string HandoffKey {get;set;}="";
 /// <summary>Deep-link base such as fet3d://playtest/handoff; the QR contains only this URL with the code.</summary>
 public string HandoffDeepLinkBaseUrl {get;set;}="";
 public bool HandoffEnabled=>Convert.TryFromBase64String(HandoffKey,new byte[32],out var bytes) && bytes==32
  && Uri.TryCreate(HandoffDeepLinkBaseUrl,UriKind.Absolute,out var link) && string.IsNullOrEmpty(link.Query) && string.IsNullOrEmpty(link.Fragment);
}
public interface IPlaytestLifecycle
{
 Task<AuthResult<PlaytestPreparation>> PrepareAsync(Guid actor,Guid family,Guid? building,Guid scenario,PreparePlaytestRequest request,string? key,CancellationToken ct);
 Task<AuthResult<PlaytestLaunch>> StartAsync(Guid actor,Guid family,Guid playtest,StartPlaytestRequest request,string? key,CancellationToken ct);
 Task<AuthResult<PlaytestStatusResponse>> GetAsync(Guid actor,Guid family,Guid playtest,CancellationToken ct)=>throw new NotSupportedException();
 Task<AuthResult<PlaytestHandoffResponse>> CreateHandoffAsync(Guid actor,Guid family,Guid playtest,string? key,CancellationToken ct)=>throw new NotSupportedException();
 Task<AuthResult<PlaytestStatusResponse>> RedeemHandoffAsync(Guid actor,Guid family,RedeemPlaytestHandoffRequest request,CancellationToken ct)=>throw new NotSupportedException();
 Task<AuthResult<PlaytestLaunch>> ReissueGrantAsync(Guid actor,Guid family,Guid playtest,string? key,CancellationToken ct)=>throw new NotSupportedException();
 Task<AuthResult<PlaytestStatusResponse>> LaunchedAsync(Guid actor,Guid family,Guid playtest,LaunchedPlaytestRequest request,CancellationToken ct)=>throw new NotSupportedException();
 Task<AuthResult<PlaytestHeartbeatResponse>> HeartbeatAsync(Guid actor,Guid family,Guid playtest,CancellationToken ct)=>throw new NotSupportedException();
 Task<AuthResult<PlaytestEventsResponse>> RecordEventsAsync(Guid actor,Guid family,Guid playtest,PlaytestEventsRequest request,CancellationToken ct)=>throw new NotSupportedException();
 Task<AuthResult<PlaytestStatusResponse>> CompleteAsync(Guid actor,Guid family,Guid playtest,CompletePlaytestRequest request,string? key,CancellationToken ct)=>throw new NotSupportedException();
 Task<AuthResult<PlaytestStatusResponse>> CancelAsync(Guid actor,Guid family,Guid playtest,string? key,CancellationToken ct)=>throw new NotSupportedException();
 Task<AuthResult<PlaytestPage>> ListAsync(Guid actor,Guid family,Guid scenario,Guid? scenarioVersionId,string? status,int page,int pageSize,CancellationToken ct)=>throw new NotSupportedException();
 Task<AuthResult<PlaytestAvailability>> AvailabilityAsync(Guid actor,Guid family,Guid scenario,Guid? scenarioVersionId,CancellationToken ct,string? packageSource=null)=>throw new NotSupportedException();
}
