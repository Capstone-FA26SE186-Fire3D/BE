using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fire3D.Application.Authentication;
using Fire3D.Application.Scenarios;
using Fire3D.Application.Scenarios.Commands.PreparePlaytestSession;
using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using NpgsqlTypes;
namespace Fire3D.Infrastructure.Scenarios;
public sealed class PlaytestLifecycle(Fire3DDbContext db,IOptions<PlaytestOptions> options):IPlaytestLifecycle
{
 private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
 public async Task<AuthResult<PlaytestPreparation>> PrepareAsync(Guid actor,Guid family,Guid? building,Guid scenario,PreparePlaytestRequest request,string? key,CancellationToken ct)
 {
  var errors=new Dictionary<string,string[]>();
  if(request.RevisionId==Guid.Empty)errors["revisionId"]=["A revision UUID is required."];
  if(request.ScenarioDraftId.HasValue==request.ScenarioVersionId.HasValue || request.ScenarioDraftId==Guid.Empty || request.ScenarioVersionId==Guid.Empty)errors["scenarioVersionId"]=["Select exactly one nonempty draft or version UUID."];
  if(request.PackageHash is not null && (request.PackageHash.Length!=64 || !request.PackageHash.All(char.IsAsciiHexDigit)))errors["packageHash"]=["Use a SHA-256 hash or omit legacy metadata."];
  if(request.ProtocolVersion?.Length>50)errors["protocolVersion"]=["Maximum 50 characters."];
  if(request.ManifestSchemaVersion?.Length>50)errors["manifestSchemaVersion"]=["Maximum 50 characters."];
  if(request.RuntimeVersion?.Length>50)errors["runtimeVersion"]=["Maximum 50 characters."];
  if(request.PackageSource is not (null or "PlaytestPackage" or "ReleasePackage"))errors["packageSource"]=["Use PlaytestPackage or ReleasePackage."];
  else if(request.PackageSource=="ReleasePackage" && request.ScenarioDraftId.HasValue)errors["scenarioVersionId"]=["A ReleasePackage trial needs a saved scenarioVersionId."];
  if(errors.Count>0)return AuthResult<PlaytestPreparation>.Fail("VALIDATION_ERROR","Playtest validation failed.",400,errors);
  var result=await Execute("Prepare",actor,family,scenario,building,request with{PackageHash=request.PackageHash?.ToLowerInvariant()},key,ct);
  return result.IsSuccess?AuthResult<PlaytestPreparation>.Ok(result.Value.Deserialize<PlaytestPreparation>(Json)!):new(default,result.Error);
 }
 public async Task<AuthResult<PlaytestLaunch>> StartAsync(Guid actor,Guid family,Guid playtest,StartPlaytestRequest request,string? key,CancellationToken ct)
 {
  if(string.IsNullOrEmpty(request.RuntimeVersion) || request.RuntimeVersion.Length>50 || !Regex.IsMatch(request.RuntimeVersion,@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100)))
   return AuthResult<PlaytestLaunch>.Fail("VALIDATION_ERROR","A canonical major.minor.patch runtime version is required.",400,new Dictionary<string,string[]>{["runtimeVersion"]=["Use major.minor.patch from the active runtime catalog."]});
  // Validate signing material before any Trial mutation; never store raw JWT in the receipt.
  if(Signing() is not { } credentials)return AuthResult<PlaytestLaunch>.Fail("PLAYTEST_LAUNCH_UNAVAILABLE","Playtest launch signing is not configured.",503);
  var result=await Execute("Start",actor,family,playtest,null,request,key,ct);
  return result.IsSuccess?AuthResult<PlaytestLaunch>.Ok(Sign(result.Value.Deserialize<PlaytestLaunch>(Json)!,credentials)):new(default,result.Error);
 }
 public async Task<AuthResult<PlaytestStatusResponse>> GetAsync(Guid actor,Guid family,Guid playtest,CancellationToken ct)=>
  Status(await Runtime("Get",actor,family,playtest,new{},null,ct));
 public async Task<AuthResult<PlaytestHandoffResponse>> CreateHandoffAsync(Guid actor,Guid family,Guid playtest,string? key,CancellationToken ct)
 {
  var config=options.Value;
  if(!config.HandoffEnabled)return AuthResult<PlaytestHandoffResponse>.Fail("PLAYTEST_HANDOFF_UNAVAILABLE","Mobile handoff is not configured.",503);
  var code=Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
  var result=await Runtime("Handoff",actor,family,playtest,new{codeHash=Hash(code),codeCiphertext=Convert.ToBase64String(Encrypt(code,playtest))},key,ct);
  if(!result.IsSuccess)return new(default,result.Error);
  // A replayed key returns the original code, recovered from its short-lived ciphertext; the fresh code above is discarded.
  string stored;
  try
  {
   if(!result.Value.TryGetProperty("codeCiphertext",out var cipher) || cipher.GetString() is not { Length:>0 } text)throw new CryptographicException("purged");
   stored=Decrypt(Convert.FromBase64String(text),playtest);
  }
  catch(Exception ex) when(ex is CryptographicException or FormatException)
  {
   // Ciphertext purged after TTL or the handoff key was rotated: the original code cannot be shown again.
   return AuthResult<PlaytestHandoffResponse>.Fail("PLAYTEST_HANDOFF_NOT_RECOVERABLE","This handoff code can no longer be shown; create a new code with a new Idempotency-Key.",409);
  }
  return AuthResult<PlaytestHandoffResponse>.Ok(new(result.Value.GetProperty("handoffId").GetGuid(),playtest,stored,
   $"{config.HandoffDeepLinkBaseUrl}?code={Uri.EscapeDataString(stored)}",result.Value.GetProperty("expiresAt").GetDateTimeOffset().UtcDateTime));
 }
 public async Task<AuthResult<PlaytestStatusResponse>> RedeemHandoffAsync(Guid actor,Guid family,RedeemPlaytestHandoffRequest request,CancellationToken ct)
 {
  if(request.Code is not { Length:43 } code || !code.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_'))
   return AuthResult<PlaytestStatusResponse>.Fail("PLAYTEST_HANDOFF_INVALID","Handoff code is not valid.",404);
  return Status(await Runtime("Redeem",actor,family,Guid.Empty,new{codeHash=Hash(code)},null,ct));
 }
 public async Task<AuthResult<PlaytestLaunch>> ReissueGrantAsync(Guid actor,Guid family,Guid playtest,string? key,CancellationToken ct)
 {
  if(Signing() is not { } credentials)return AuthResult<PlaytestLaunch>.Fail("PLAYTEST_LAUNCH_UNAVAILABLE","Playtest launch signing is not configured.",503);
  var result=await Runtime("Reissue",actor,family,playtest,new{},key,ct);
  return result.IsSuccess?AuthResult<PlaytestLaunch>.Ok(Sign(result.Value.Deserialize<PlaytestLaunch>(Json)!,credentials)):new(default,result.Error);
 }
 public async Task<AuthResult<PlaytestStatusResponse>> LaunchedAsync(Guid actor,Guid family,Guid playtest,LaunchedPlaytestRequest request,CancellationToken ct)
 {
  if(request.Generation<1)return AuthResult<PlaytestStatusResponse>.Fail("VALIDATION_ERROR","generation must identify the launch grant.",422);
  return Status(await Runtime("Launched",actor,family,playtest,request,null,ct));
 }
 public async Task<AuthResult<PlaytestHeartbeatResponse>> HeartbeatAsync(Guid actor,Guid family,Guid playtest,CancellationToken ct)
 {
  var result=await Runtime("Heartbeat",actor,family,playtest,new{},null,ct);
  return result.IsSuccess?AuthResult<PlaytestHeartbeatResponse>.Ok(result.Value.GetProperty("result").Deserialize<PlaytestHeartbeatResponse>(Json)!):new(default,result.Error);
 }
 public async Task<AuthResult<PlaytestEventsResponse>> RecordEventsAsync(Guid actor,Guid family,Guid playtest,PlaytestEventsRequest request,CancellationToken ct)
 {
  if(request.Events is not { Count: >=1 and <=500 } events || events.Any(e=>e is null || e.EventId==Guid.Empty || e.Sequence<1 || string.IsNullOrWhiteSpace(e.SchemaVersion) || e.SchemaVersion.Length>32
   || string.IsNullOrWhiteSpace(e.Type) || e.Type.Length>100 || e.Payload.ValueKind!=JsonValueKind.Object) || events.Select(e=>e.EventId).Distinct().Count()!=events.Count)
   return AuthResult<PlaytestEventsResponse>.Fail("VALIDATION_ERROR","Send 1-500 events with unique eventId, sequence >= 1, schemaVersion, type and an object payload.",422);
  var result=await Runtime("Events",actor,family,playtest,new{events=events.Select(e=>new{eventId=e.EventId,sequence=e.Sequence,schemaVersion=e.SchemaVersion,type=e.Type,occurredAt=e.OccurredAt?.ToUniversalTime().ToString("O"),payload=e.Payload})},null,ct);
  return result.IsSuccess?AuthResult<PlaytestEventsResponse>.Ok(result.Value.GetProperty("result").Deserialize<PlaytestEventsResponse>(Json)!):new(default,result.Error);
 }
 public async Task<AuthResult<PlaytestStatusResponse>> CompleteAsync(Guid actor,Guid family,Guid playtest,CompletePlaytestRequest request,string? key,CancellationToken ct)
 {
  if(request.LastEventSequence<0 || request.Summary is { } summary && summary.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined))
   return AuthResult<PlaytestStatusResponse>.Fail("VALIDATION_ERROR","lastEventSequence must be >= 0 and summary an object.",422);
  object input=request.Summary is { ValueKind: JsonValueKind.Object } s?new{lastEventSequence=request.LastEventSequence,summary=s}:new{lastEventSequence=request.LastEventSequence};
  return Status(await Runtime("Complete",actor,family,playtest,input,key,ct));
 }
 public async Task<AuthResult<PlaytestStatusResponse>> CancelAsync(Guid actor,Guid family,Guid playtest,string? key,CancellationToken ct)=>
  Status(await Runtime("Cancel",actor,family,playtest,new{},key,ct));

 private static AuthResult<PlaytestStatusResponse> Status(AuthResult<JsonElement> result)=>
  result.IsSuccess?AuthResult<PlaytestStatusResponse>.Ok(result.Value.GetProperty("result").Deserialize<PlaytestStatusResponse>(Json)!):new(default,result.Error);
 private SigningCredentials? Signing()
 {
  var config=options.Value;
  if(!config.Enabled)return null;
  var credentials=new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config.SigningKey)),SecurityAlgorithms.HmacSha256);
  if(credentials.Key.KeySize<256)throw new InvalidOperationException("Invalid playtest signing key.");
  return credentials;
 }
 private PlaytestLaunch Sign(PlaytestLaunch launch,SigningCredentials credentials)
 {
  var config=options.Value;
  var claims=new[]{new Claim("purpose","playtest"),new Claim(JwtRegisteredClaimNames.Sub,launch.ActorId.ToString()),new Claim("sid",launch.FamilyId.ToString()),new Claim("playtest_id",launch.PlaytestId.ToString()),new Claim("scenario_version_id",launch.ScenarioVersionId.ToString()),new Claim("artifact_id",launch.ArtifactId.ToString()),new Claim("validation_run_id",launch.ValidationRunId.ToString()),new Claim("package_hash",launch.PackageHash),new Claim("manifest_hash",launch.ManifestHash),new Claim("build_target",launch.BuildTarget),new Claim("runtime_version",launch.RuntimeVersion),new Claim("protocol_version",launch.ProtocolVersion),new Claim("manifest_schema_version",launch.ManifestSchemaVersion),new Claim("package_source",launch.PackageSource),new Claim("grant_generation",launch.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),ClaimValueTypes.Integer32),new Claim(JwtRegisteredClaimNames.Jti,$"{launch.PlaytestId}:{launch.Generation}")};
  var jwt=new JwtSecurityToken(config.Issuer,config.Audience,claims,launch.IssuedAt,launch.ExpiresAt,credentials);
  return launch with{LaunchGrant=new JwtSecurityTokenHandler().WriteToken(jwt)};
 }
 private static string Hash(string code)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
 // AES-GCM with the playtest ID as associated data: a ciphertext cannot be replayed for another playtest.
 private byte[] Encrypt(string code,Guid playtest)
 {
  using var aes=new AesGcm(Convert.FromBase64String(options.Value.HandoffKey),16);
  var nonce=RandomNumberGenerator.GetBytes(12);var plain=Encoding.UTF8.GetBytes(code);var cipher=new byte[plain.Length];var tag=new byte[16];
  aes.Encrypt(nonce,plain,cipher,tag,playtest.ToByteArray());
  return [..nonce,..tag,..cipher];
 }
 private string Decrypt(byte[] value,Guid playtest)
 {
  if(value.Length<=28)throw new CryptographicException("Handoff ciphertext is truncated.");
  using var aes=new AesGcm(Convert.FromBase64String(options.Value.HandoffKey),16);
  var plain=new byte[value.Length-28];
  aes.Decrypt(value.AsSpan(0,12),value.AsSpan(28),value.AsSpan(12,16),plain,playtest.ToByteArray());
  return Encoding.UTF8.GetString(plain);
 }
 private static readonly string[] PlaytestStatuses=["Created","Launching","Running","Completed","Cancelled"];
 public async Task<AuthResult<PlaytestPage>> ListAsync(Guid actor,Guid family,Guid scenario,Guid? scenarioVersionId,string? status,int page,int pageSize,CancellationToken ct)
 {
  var errors=new Dictionary<string,string[]>();
  var known=status is null?null:PlaytestStatuses.FirstOrDefault(x=>x.Equals(status.Trim(),StringComparison.OrdinalIgnoreCase));
  if(status is not null && known is null)errors["status"]=["status must be Created, Launching, Running, Completed or Cancelled."];
  if(page<1)errors["page"]=["page must be at least 1."];
  if(pageSize is <1 or >100)errors["pageSize"]=["pageSize must be 1-100."];
  if(errors.Count>0)return AuthResult<PlaytestPage>.Fail("VALIDATION_ERROR","Playtest list filters are invalid.",400,errors);
  var result=await Read("List",actor,family,scenario,new{scenarioVersionId,status=known,page,pageSize},ct);
  return result.IsSuccess?AuthResult<PlaytestPage>.Ok(result.Value.GetProperty("result").Deserialize<PlaytestPage>(Json)!):new(default,result.Error);
 }
 public async Task<AuthResult<PlaytestAvailability>> AvailabilityAsync(Guid actor,Guid family,Guid scenario,Guid? scenarioVersionId,CancellationToken ct,string? packageSource=null)
 {
  if(packageSource is not (null or "PlaytestPackage" or "ReleasePackage"))
   return AuthResult<PlaytestAvailability>.Fail("VALIDATION_ERROR","packageSource must be PlaytestPackage or ReleasePackage.",400,new Dictionary<string,string[]>{["packageSource"]=["Use PlaytestPackage or ReleasePackage."]});
  var result=await Read("Availability",actor,family,scenario,new{scenarioVersionId,packageSource},ct);
  if(!result.IsSuccess)return new(default,result.Error);
  var body=result.Value.GetProperty("result");
  var launch=Signing() is not null;var handoff=options.Value.HandoffEnabled;
  var blockers=new List<string>();
  if(!launch)blockers.Add("PLAYTEST_LAUNCH_UNAVAILABLE");
  if(!handoff)blockers.Add("PLAYTEST_HANDOFF_UNAVAILABLE");
  blockers.AddRange(body.GetProperty("blockers").EnumerateArray().Select(x=>x.GetString()!));
  return AuthResult<PlaytestAvailability>.Ok(new(launch,handoff,body.GetProperty("entitlement").Deserialize<PlaytestEntitlementView>(Json)!,
   body.GetProperty("scenarioVersionId").ValueKind==JsonValueKind.Null?null:body.GetProperty("scenarioVersionId").GetGuid(),
   body.GetProperty("packageReady").ValueKind==JsonValueKind.Null?null:body.GetProperty("packageReady").GetBoolean(),blockers,blockers.Count==0,
   body.GetProperty("packageSource").GetString()!,body.TryGetProperty("releasePackage",out var release)&&release.ValueKind==JsonValueKind.Object?release.Deserialize<PlaytestReleasePackageView>(Json):null));
 }
 private Task<AuthResult<JsonElement>> Read(string action,Guid actor,Guid family,Guid scenario,object input,CancellationToken ct)=>
  Gate("SELECT playtest_read_gate(@action,@actor,@family,@resource,@input)::text",action,actor,family,scenario,null,input,null,ct);
 private Task<AuthResult<JsonElement>> Runtime(string action,Guid actor,Guid family,Guid playtest,object input,string? key,CancellationToken ct)=>
  Gate("SELECT playtest_runtime_gate(@action,@actor,@family,@resource,@input,@key)::text",action,actor,family,playtest,null,input,key,ct);
 private Task<AuthResult<JsonElement>> Execute(string action,Guid actor,Guid family,Guid resource,Guid? building,object input,string? key,CancellationToken ct)=>
  Gate("SELECT playtest_lifecycle_gate(@action,@actor,@family,@resource,@building,@input,@key)::text",action,actor,family,resource,building,input,key,ct);
 private async Task<AuthResult<JsonElement>> Gate(string sql,string action,Guid actor,Guid family,Guid resource,Guid? building,object input,string? key,CancellationToken ct)
 {
  await db.Database.OpenConnectionAsync(ct);
  await using var command=new NpgsqlCommand(sql,(NpgsqlConnection)db.Database.GetDbConnection());
  command.Parameters.AddWithValue("action",action);command.Parameters.AddWithValue("actor",actor);command.Parameters.AddWithValue("family",family);command.Parameters.AddWithValue("resource",resource);
  if(sql.Contains("@building"))command.Parameters.AddWithValue("building",NpgsqlDbType.Uuid,(object?)building??DBNull.Value);
  command.Parameters.AddWithValue("input",NpgsqlDbType.Jsonb,JsonSerializer.Serialize(input,Json));
  if(sql.Contains("@key"))command.Parameters.AddWithValue("key",NpgsqlDbType.Text,(object?)key??DBNull.Value);
  using var document=JsonDocument.Parse((string)(await command.ExecuteScalarAsync(ct))!);var value=document.RootElement;
  if(value.GetProperty("code").GetString()=="OK")return AuthResult<JsonElement>.Ok(value.Clone());
  var errors=value.TryGetProperty("errors",out var fields)?fields.Deserialize<Dictionary<string,string[]>>():null;
  var code=value.GetProperty("code").GetString()!;
  var message=code switch{"RUNTIME_INCOMPATIBLE"=>"Runtime is not active or does not support this package's version, protocol, schema and capabilities.","PLAYTEST_ENTITLEMENT_REQUIRED"=>"This Building needs a current paid service entitlement or remaining Trial playtest units.","DRAFT_SNAPSHOT_REQUIRED"=>"Snapshot the current draft before requesting its package build.","PLAYTEST_PACKAGE_REQUIRED"=>"Build and validate a package for this exact immutable version first.",
   "PLAYTEST_PACKAGE_QA_NOT_PASSED"=>"The ReleasePackage of this version did not pass QA; fix the issues and build again.",
   "PLAYTEST_PACKAGE_STALE"=>"The pinned package is no longer the version's current QA-passed ReleasePackage (rebuilt, released differently or built before the IFC geometry changed); prepare a new trial.",
   "PLAYTEST_PACKAGE_MISMATCH"=>"The ReleasePackage does not match this version's revision, scenario hash or release record.",
   "PLAYTEST_PACKAGE_REVOKED"=>"The release of this version was revoked; its package cannot be trialled.",
   "PACKAGE_METADATA_MISMATCH"=>"The package hash or contract metadata does not match the server-selected package.","PLAYTEST_GRANT_EXPIRED"=>"The launch grant has expired; it cannot be renewed by replay.",
   "PLAYTEST_GRANT_STALE"=>"A newer launch grant generation exists; use the current grant.","PLAYTEST_HANDOFF_EXPIRED"=>"The handoff code expired or was replaced; create a new code.","PLAYTEST_HANDOFF_USED"=>"The handoff code was already redeemed by another session.","PLAYTEST_HANDOFF_REVOKED"=>"The handoff code was replaced or cancelled.","PLAYTEST_HANDOFF_ISSUER_INVALID"=>"The Web session that issued the code is no longer valid.","PLAYTEST_HANDOFF_INVALID"=>"Handoff code is not valid.","PLAYTEST_TERMINAL"=>"The playtest already ended.","PLAYTEST_EVENTS_INCOMPLETE"=>"Send every event up to lastEventSequence before completing.","PLAYTEST_SESSION_MISMATCH"=>"Only the launching session can perform this action.",
   _=>"Playtest request was rejected. Check session, ownership, pinned package and idempotency input."};
  return AuthResult<JsonElement>.Fail(code,message,value.GetProperty("status").GetInt32(),errors);
 }
}
