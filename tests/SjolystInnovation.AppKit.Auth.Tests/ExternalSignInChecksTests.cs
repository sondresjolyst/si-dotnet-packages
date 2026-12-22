using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace SjolystInnovation.AppKit.Auth.Tests;

public sealed class ExternalSignInChecksTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ServiceProvider _services;
    private readonly AsyncServiceScope _scope;

    public ExternalSignInChecksTests()
    {
        _connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddDbContext<IdentityTestDbContext>(o => o.UseSqlite(_connection));
        services.AddAppKitIdentity<IdentityTestUser, IdentityTestDbContext>(o => o.SignIn.RequireConfirmedEmail = true);
        _services = services.BuildServiceProvider();
        _scope = _services.CreateAsyncScope();
        _scope.ServiceProvider.GetRequiredService<IdentityTestDbContext>().Database.EnsureCreated();
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private UserManager<IdentityTestUser> Users => _scope.ServiceProvider.GetRequiredService<UserManager<IdentityTestUser>>();

    private SignInManager<IdentityTestUser> SignIn => _scope.ServiceProvider.GetRequiredService<SignInManager<IdentityTestUser>>();

    private async Task<IdentityTestUser> UserAsync(bool confirmed = true, DateTimeOffset? lockoutEnd = null)
    {
        var user = new IdentityTestUser { Id = "u1", UserName = "u1", Email = "u1@example.invalid", EmailConfirmed = confirmed, LockoutEnd = lockoutEnd };
        Assert.True((await Users.CreateAsync(user)).Succeeded);
        return user;
    }

    [Fact]
    public async Task A_user_who_may_sign_in_passes()
    {
        var user = await UserAsync();

        Assert.Null(await ExternalSignInChecks.CheckUserAsync(Users, SignIn, user));
    }

    [Fact]
    public async Task A_locked_out_user_is_refused_with_LockedOut()
    {
        var user = await UserAsync(lockoutEnd: DateTimeOffset.UtcNow.AddMinutes(30));

        Assert.Equal(ExternalSignInRefusal.LockedOut, await ExternalSignInChecks.CheckUserAsync(Users, SignIn, user));
    }

    [Fact]
    public async Task A_user_CanSignInAsync_refuses_is_refused_with_CannotSignIn()
    {
        var user = await UserAsync(confirmed: false);

        Assert.Equal(ExternalSignInRefusal.CannotSignIn, await ExternalSignInChecks.CheckUserAsync(Users, SignIn, user));
    }

    [Fact]
    public async Task Lockout_is_checked_before_CanSignInAsync()
    {
        var user = await UserAsync(confirmed: false, lockoutEnd: DateTimeOffset.MaxValue);

        Assert.Equal(ExternalSignInRefusal.LockedOut, await ExternalSignInChecks.CheckUserAsync(Users, SignIn, user));
    }

    [Fact]
    public async Task CheckUserAsync_refuses_null_arguments_before_it_returns_a_task()
    {
        var user = await UserAsync();

        Assert.Equal("users", Assert.Throws<ArgumentNullException>(() => { _ = ExternalSignInChecks.CheckUserAsync(null!, SignIn, user); }).ParamName);
        Assert.Equal("signIn", Assert.Throws<ArgumentNullException>(() => { _ = ExternalSignInChecks.CheckUserAsync(Users, null!, user); }).ParamName);
        Assert.Equal("user", Assert.Throws<ArgumentNullException>(() => { _ = ExternalSignInChecks.CheckUserAsync(Users, SignIn, null!); }).ParamName);
    }

    [Fact]
    public void CompleteAsync_refuses_a_null_result_before_it_returns_a_task() =>
        Assert.Equal("result", Assert.Throws<ArgumentNullException>(() =>
        {
            _ = ExternalSignInChecks.CompleteAsync<IdentityTestUser>(null!, CancellationToken.None);
        }).ParamName);

    [Fact]
    public async Task Complete_without_a_completion_returns_null()
    {
        var result = ExternalSignInResult<IdentityTestUser>.Success(new IdentityTestUser { Id = "u1" });

        Assert.Null(await ExternalSignInChecks.CompleteAsync(result, CancellationToken.None));
    }

    [Fact]
    public async Task Complete_runs_the_completion_with_the_user_and_the_token()
    {
        var user = new IdentityTestUser { Id = "u1" };
        using var cancellation = new CancellationTokenSource();
        (IdentityTestUser User, CancellationToken Token)? received = null;
        var result = ExternalSignInResult<IdentityTestUser>.Success(user, (u, token) =>
        {
            received = (u, token);
            return Task.CompletedTask;
        });

        Assert.Null(await ExternalSignInChecks.CompleteAsync(result, cancellation.Token));
        Assert.Same(user, received?.User);
        Assert.Equal(cancellation.Token, received?.Token);
    }

    [Fact]
    public async Task Complete_returns_the_exception_the_completion_threw()
    {
        var thrown = new InvalidOperationException("The provider could not store its tokens.");
        var result = ExternalSignInResult<IdentityTestUser>.Success(new IdentityTestUser { Id = "u1" }, (_, _) => throw thrown);

        Assert.Same(thrown, await ExternalSignInChecks.CompleteAsync(result, CancellationToken.None));
    }

    [Fact]
    public async Task Complete_lets_a_cancellation_of_its_token_through()
    {
        using var cancellation = new CancellationTokenSource();
        var result = ExternalSignInResult<IdentityTestUser>.Success(new IdentityTestUser { Id = "u1" }, async (_, token) =>
        {
            await cancellation.CancelAsync();
            token.ThrowIfCancellationRequested();
        });

        await Assert.ThrowsAsync<OperationCanceledException>(() => ExternalSignInChecks.CompleteAsync(result, cancellation.Token));
    }

    [Fact]
    public async Task Complete_returns_a_timeout_while_its_token_is_not_cancelled()
    {
        var thrown = new TaskCanceledException("The provider timed out.");
        var result = ExternalSignInResult<IdentityTestUser>.Success(new IdentityTestUser { Id = "u1" }, (_, _) => throw thrown);

        Assert.Same(thrown, await ExternalSignInChecks.CompleteAsync(result, CancellationToken.None));
    }

    [Fact]
    public void Complete_refuses_a_failure_before_it_returns_a_task() =>
        Assert.Equal("result", Assert.Throws<ArgumentException>(() =>
        {
            _ = ExternalSignInChecks.CompleteAsync(ExternalSignInResult<IdentityTestUser>.Failure("notAllowed", 403), CancellationToken.None);
        }).ParamName);
}
