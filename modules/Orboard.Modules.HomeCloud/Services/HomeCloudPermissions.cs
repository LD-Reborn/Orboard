using OrchardCore;
using OrchardCore.Security.Permissions;

namespace Orboard.Modules.HomeCloud.Services;

public static class HomeCloudPermissions
{
    public static readonly Permission ManageKnowledgeBase = new(
        "ManageKnowledgeBase",
        "KnowledgebaseMCP-Verbindungen und Synchronisation verwalten",
        isSecurityCritical: true);
}

public sealed class HomeCloudPermissionProvider : IPermissionProvider
{
    private static readonly Permission[] Permissions = [HomeCloudPermissions.ManageKnowledgeBase];

    public Task<IEnumerable<Permission>> GetPermissionsAsync() =>
        Task.FromResult<IEnumerable<Permission>>(Permissions);

    public IEnumerable<PermissionStereotype> GetDefaultStereotypes() =>
    [
        new PermissionStereotype
        {
            Name = OrchardCoreConstants.Roles.Administrator,
            Permissions = Permissions,
        },
    ];
}
