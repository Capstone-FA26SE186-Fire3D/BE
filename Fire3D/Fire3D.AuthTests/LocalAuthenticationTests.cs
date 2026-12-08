using Fire3D.Application.Authentication;
using Fire3D.Application.Authentication.Commands.ResetPassword;
using Fire3D.Domain.Entities;
using Fire3D.Infrastructure.Authentication;
using Xunit;

namespace Fire3D.AuthTests;

public class LocalAuthenticationTests
{
    private sealed class Transaction : IAuthTransaction
    {
        public Task CommitAsync(CancellationToken ct)=>Task.CompletedTask;
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
    [Fact]
    public async Task Google_cannot_link_an_existing_local_account_by_email()
    {
        var local=new User { Id=Guid.NewGuid(),Email="user@example.test",PasswordHash="existing",IsActive=true };
        var accounts=ResetProxy.For<IAuthStore>((method,_)=>method switch {
            "FindUserByFirebaseUidAsync" => Task.FromResult<User?>(null),
            "FindUserByEmailAsync" => Task.FromResult<User?>(local),
            "BeginUserTransactionAsync" => Task.FromResult<IAuthTransaction>(new Transaction()),
            _ => throw new Exception("Must not mutate account: "+method)
        });
        var provider=ResetProxy.For<Fire3D.Application.Authentication.Abstractions.IIdentityProvider>((_,_)=>
            Task.FromResult(new Fire3D.Application.Authentication.Abstractions.VerifiedIdentity("google-uid",local.Email)));
        var tokens=ResetProxy.For<ITokenService>((_,_)=>throw new Exception("Must not issue session"));
        var handler=new Fire3D.Application.Authentication.Commands.FirebaseLogin.ExchangeFirebaseTokenCommandHandler(accounts,tokens,provider,TimeProvider.System,GoogleOnboardingTestDoubles.Proofs());
        Assert.Equal("ACCOUNT_LINK_REQUIRED",(await handler.Handle(new("id-token"),default)).Error?.Code);
        Assert.Null(local.FirebaseUid);
    }
    [Fact]
    public async Task New_google_identity_requires_onboarding_without_creating_a_trainee()
    {
        var accounts=ResetProxy.For<IAuthStore>((method,_)=>method switch {
            "FindUserByFirebaseUidAsync" or "FindUserByEmailAsync" => Task.FromResult<User?>(null),
            _ => throw new Exception("Must not mutate account: "+method)
        });
        var provider=ResetProxy.For<Fire3D.Application.Authentication.Abstractions.IIdentityProvider>((_,_)=>
            Task.FromResult(new Fire3D.Application.Authentication.Abstractions.VerifiedIdentity("google-uid","new@example.test")));
        var tokens=ResetProxy.For<ITokenService>((_,_)=>throw new Exception("Must not issue session"));
        var handler=new Fire3D.Application.Authentication.Commands.FirebaseLogin.ExchangeFirebaseTokenCommandHandler(accounts,tokens,provider,TimeProvider.System,GoogleOnboardingTestDoubles.Proofs());

        var result=await handler.Handle(new("id-token"),default);

        Assert.True(result.IsSuccess);
        Assert.Equal("OnboardingRequired",result.Value?.Status);
        Assert.Null(result.Value?.Authentication);
    }
    [Fact]
    public void Passwords_are_salted_and_verified_without_exposing_hash()
    {
        var service=new PasswordService();var user=new User();
        user.PasswordHash=service.Hash(user,"StrongPassword12!");
        Assert.NotEqual(user.PasswordHash,service.Hash(user,"StrongPassword12!"));
        Assert.True(service.Verify(user,"StrongPassword12!",out _));
        Assert.False(service.Verify(user,"wrong",out _));
        Assert.DoesNotContain("PasswordHash",System.Text.Json.JsonSerializer.Serialize(user));
    }
    [Theory] [InlineData(5)] [InlineData(129)]
    public async Task Bad_password_does_not_reach_reset_store(int length)
    {
        var store=ResetProxy.For<ILocalPasswordReset>((_,_)=>throw new Exception("Unexpected mutation"));
        var result=await new ResetPasswordCommandHandler(store).Handle(new("a@example.test","123456",new string('x',length)),default);
        Assert.Equal("INVALID_PASSWORD",result.Error?.Code);
    }
    [Theory]
    [InlineData("a@example.test","firebase-code","INVALID_RESET_CODE")] // An old Firebase oobCode or link token is not a code.
    [InlineData("a@example.test",null,"INVALID_RESET_CODE")]
    [InlineData("a@example.test","12345","INVALID_RESET_CODE")]
    [InlineData("a@example.test","1234567","INVALID_RESET_CODE")]
    [InlineData("a@example.test","12345a","INVALID_RESET_CODE")]
    [InlineData("not-an-email","123456","INVALID_EMAIL")]
    public async Task Malformed_reset_request_does_not_reach_reset_store(string email,string? code,string error)
    {
        var store=ResetProxy.For<ILocalPasswordReset>((_,_)=>throw new Exception("Unexpected mutation"));
        var result=await new ResetPasswordCommandHandler(store).Handle(new(email,code!,"StrongPassword12!"),default);
        Assert.Equal((400,error),(result.Error?.Status,result.Error?.Code));
    }
    [Theory]
    [InlineData(PasswordResetOutcome.Reset,null)]
    [InlineData(PasswordResetOutcome.Invalid,"INVALID_RESET_CODE")]
    [InlineData(PasswordResetOutcome.Expired,"RESET_CODE_EXPIRED")]
    [InlineData(PasswordResetOutcome.Locked,"RESET_CODE_LOCKED")]
    public async Task Reset_outcome_maps_to_error_code(PasswordResetOutcome outcome,string? error)
    {
        string? seen=null;
        var store=ResetProxy.For<ILocalPasswordReset>((method,args)=>{seen=(string)args[0]!;return method=="ResetAsync"?Task.FromResult(outcome):throw new InvalidOperationException(method);});
        var result=await new ResetPasswordCommandHandler(store).Handle(new(" A@Example.test ","012345","StrongPassword12!"),default);
        Assert.Equal(error,result.Error?.Code);
        Assert.Equal("a@example.test",seen);
    }
}
