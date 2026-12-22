using Microsoft.AspNetCore.Identity;

namespace SjolystInnovation.AppKit.Auth;

/// <summary>
/// Why <see cref="ExternalSignInChecks.CheckUserAsync{TUser}"/> refused a user. A caller refuses the sign-in for any
/// value, including one added later.
/// </summary>
public enum ExternalSignInRefusal
{
    /// <summary><see cref="UserManager{TUser}.IsLockedOutAsync"/> says the user is locked out.</summary>
    LockedOut = 1,

    /// <summary>
    /// <see cref="SignInManager{TUser}.CanSignInAsync"/> refused the user, for example one with an unconfirmed email when
    /// the app requires a confirmed one.
    /// </summary>
    CannotSignIn = 2,
}

/// <summary>
/// The checks every host of an external sign-in runs after the provider returned a user. A host runs
/// <see cref="CheckUserAsync{TUser}"/> and its own app checks, in either order, and runs
/// <see cref="CompleteAsync{TUser}"/> only for a user who passed all of them. AppKit.Auth's external sign-in endpoint
/// and the login page of AppKit.Mcp use them.
/// </summary>
public static class ExternalSignInChecks
{
    /// <summary>
    /// Checks that <paramref name="user"/> may sign in. A user who is locked out is refused with
    /// <see cref="ExternalSignInRefusal.LockedOut"/>, whatever the lockout end date. A user that
    /// <see cref="SignInManager{TUser}.CanSignInAsync"/> refuses is refused with
    /// <see cref="ExternalSignInRefusal.CannotSignIn"/>. Returns null when the user passed both.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="users"/>, <paramref name="signIn"/> or <paramref name="user"/> is null.</exception>
    public static Task<ExternalSignInRefusal?> CheckUserAsync<TUser>(UserManager<TUser> users, SignInManager<TUser> signIn, TUser user)
        where TUser : class
    {
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(signIn);
        ArgumentNullException.ThrowIfNull(user);
        return CheckUserCoreAsync(users, signIn, user);
    }

    /// <summary>
    /// Runs the completion of <paramref name="result"/>, if it has one, for its user. Returns null when there is no
    /// completion or it finished. Returns the exception when it threw one, and the host then refuses the sign-in. An
    /// <see cref="OperationCanceledException"/> is returned the same way, unless <paramref name="cancellationToken"/>
    /// is cancelled. Then it is not caught.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="result"/> is not a success.</exception>
    public static Task<Exception?> CompleteAsync<TUser>(ExternalSignInResult<TUser> result, CancellationToken cancellationToken)
        where TUser : IdentityUser
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.User is not { } user)
            throw new ArgumentException("Only a successful sign-in can be completed.", nameof(result));
        return result.Complete is { } complete ? CompleteCoreAsync(complete, user, cancellationToken) : Task.FromResult<Exception?>(null);
    }

    private static async Task<ExternalSignInRefusal?> CheckUserCoreAsync<TUser>(UserManager<TUser> users, SignInManager<TUser> signIn, TUser user)
        where TUser : class
    {
        if (await users.IsLockedOutAsync(user))
            return ExternalSignInRefusal.LockedOut;
        if (!await signIn.CanSignInAsync(user))
            return ExternalSignInRefusal.CannotSignIn;
        return null;
    }

    private static async Task<Exception?> CompleteCoreAsync<TUser>(Func<TUser, CancellationToken, Task> complete, TUser user,
        CancellationToken cancellationToken)
    {
        try
        {
            await complete(user, cancellationToken);
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return e;
        }
    }
}
