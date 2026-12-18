using System.Text.Json;
using Fire3D.Application.Learning;
using Fire3D.Infrastructure.Buildings;
using Fire3D.Infrastructure.Ifc;
using Fire3D.Infrastructure.Learning;
using Fire3D.Infrastructure.Releases;
using Microsoft.Extensions.Options;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Review3_qr_view_download_start_replay_allocate_zero_zero_zero_one_zero_seats()
    {
        var f=await PublishedTraining();
        var trainee=await SeedTrainee();
        Task<object?> Seats()=>ScalarAsync($"SELECT count(*) FROM billing_learner_seats WHERE entitlement_id='{f.Entitlement}' AND trainee_id='{trainee.Id}'");
        await WithLearnerRuntime(async runtime=>
        {
            await using var db=BuildingContext(runtime);
            var qr=new BuildingQrCodes(db);
            var issued=await qr.CreateAsync(f.Owner,f.OwnerFamily,f.Building,new("Review 3 lobby"),default);
            Assert.True(issued.IsSuccess,issued.Error?.Code);
            Assert.True((await qr.ResolveAsync(trainee.Id,trainee.Family,issued.Value!.Token,default)).IsSuccess);
            Assert.Equal(0L,await Seats());

            await using var reader=BuildingContext(testConnection);
            var trainings=await new TrainingReadStore(reader).GetTrainingsByBuildingAsync(trainee.Id,f.Building,null,default,trainee.Family);
            Assert.True(trainings.IsSuccess,trainings.Error?.Code);
            Assert.Contains(trainings.Value!,t=>t.Id==f.Training);
            Assert.Equal(0L,await Seats());

            var store=new LearnerSessions(db,Options.Create(LearnerOptions));
            var caller=new LearnerCaller(trainee.Id,trainee.Family,null);
            var prepared=await store.PrepareAsync(caller,new(f.Training,"Learn","1.0.0"),"review3-prepare",default);
            Assert.True(prepared.IsSuccess,prepared.Error?.Code);
            Assert.Equal(0L,await Seats());
            var id=prepared.Value!.Id;
            var metadata=JsonSerializer.Serialize(PackageMetadata());
            await ExecuteAsync($"UPDATE revision_artifacts SET schema_version='fet3d.package/1',object_key='worker-output/o/j/l/manifest.json',metadata=metadata||'{metadata}'::jsonb WHERE id=(SELECT (package->>'manifestArtifactId')::uuid FROM training_session_preparations WHERE id='{id}')");
            Assert.True((await new RuntimePackageFilesStore(reader).GetAsync("Training",trainee.Id,trainee.Family,id,default)).IsSuccess);
            Assert.Equal(0L,await Seats());

            Assert.True((await store.StartAsync(caller,id,"review3-start",default)).IsSuccess);
            Assert.Equal(1L,await Seats());
            Assert.True((await store.StartAsync(caller,id,"review3-start",default)).IsSuccess);
            Assert.Equal(1L,await Seats());
            var repeat=await store.PrepareAsync(caller,new(f.Training,"Learn","1.0.0"),"review3-repeat-prepare",default);
            Assert.True(repeat.IsSuccess,repeat.Error?.Code);
            Assert.True((await store.StartAsync(caller,repeat.Value!.Id,"review3-repeat-start",default)).IsSuccess);
            Assert.Equal(1L,await Seats());
        });
    }
}
