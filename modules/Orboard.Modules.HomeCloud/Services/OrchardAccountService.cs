using Microsoft.AspNetCore.Identity;
using OrchardCore.Users;
using OrchardCore.Users.Models;
using OrchardCore.Users.Services;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>
/// Prüft den aktuellen OrchardCore-Kontostatus auch für eigenständige
/// Basic-/Bearer-Zugänge. Browser-Sessions und CSRF-Tokens ersetzen diese Prüfung nicht.
/// </summary>
public sealed class OrchardAccountService(
    IUserService users,
    UserManager<IUser> userManager,
    SignInManager<IUser> signInManager)
{
    public async Task<bool> IsAllowedAsync(IUser? user)
    {
        if (user is null)
        {
            return false;
        }

        // OrchardCore behandelt ein deaktiviertes Konto wie "not allowed".
        if (user is not User orchardUser || !orchardUser.IsEnabled)
        {
            return false;
        }

        // Dieselben beiden Identity-Prüfungen wie beim Browser-Login:
        // Lockout und die von Identity konfigurierten Anmeldebeschränkungen.
        if (await userManager.IsLockedOutAsync(user))
        {
            return false;
        }

        return await signInManager.CanSignInAsync(user);
    }

    public async Task<bool> IsAllowedAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return false;
        }

        return await IsAllowedAsync(await users.GetUserByUniqueIdAsync(userId));
    }
}
