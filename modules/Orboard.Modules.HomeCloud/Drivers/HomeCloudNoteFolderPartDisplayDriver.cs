using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using OrchardCore.ContentManagement.Display.ContentDisplay;
using OrchardCore.ContentManagement.Display.Models;
using OrchardCore.Contents;
using OrchardCore.DisplayManagement.Views;
using Orboard.Modules.HomeCloud.ContentParts;
using Orboard.Modules.HomeCloud.Models;
using Orboard.Modules.HomeCloud.Services;

namespace Orboard.Modules.HomeCloud.Drivers;

/// <summary>Editor für die KB-Einstellungen eines Notizen-Ordners.</summary>
public sealed class HomeCloudNoteFolderPartDisplayDriver(
    KnowledgeBaseSecurityService security,
    KnowledgeBaseSyncOutboxService outbox,
    IAuthorizationService authorizationService,
    IHttpContextAccessor httpContextAccessor)
    : ContentPartDisplayDriver<HomeCloudNoteFolderPart>
{
    public override async Task<IDisplayResult> EditAsync(
        HomeCloudNoteFolderPart part, BuildPartEditorContext context)
    {
        var canManage = await CanManageAsync(part);
        KnowledgeBaseSyncOutbox? syncStatus = null;
        if (part.ContentItem is not null && httpContextAccessor.HttpContext?.User.Identity?.IsAuthenticated == true)
        {
            var userId = HomeCloudUser.Current(httpContextAccessor.HttpContext.User).Id;
            var cancellationToken = httpContextAccessor.HttpContext.RequestAborted;
            syncStatus = await outbox.GetLatestAsync(part.ContentItem.ContentItemId, userId, cancellationToken);
        }
        return Initialize<HomeCloudNoteFolderEditViewModel>("HomeCloudNoteFolderPart_Edit", model =>
        {
            model.CanManageKnowledgeBase = canManage;
            model.KnowledgeBaseSyncError = syncStatus?.Status == "failed" ? syncStatus.Error : null;
            model.KnowledgeBasePendingOperations = syncStatus?.Status == "pending" ? 1 : 0;
            model.KnowledgeBaseUrl = part.KnowledgeBaseUrl;
            model.KnowledgeBaseTokenEnv = part.KnowledgeBaseTokenEnv;
            model.KnowledgeBaseName = part.KnowledgeBaseName;
            model.KnowledgeBaseSync = part.KnowledgeBaseSync;
        }).Location("Content");
    }

    public override async Task<IDisplayResult> UpdateAsync(
        HomeCloudNoteFolderPart part, UpdatePartEditorContext context)
    {
        var model = new HomeCloudNoteFolderEditViewModel();
        await context.Updater.TryUpdateModelAsync(model, Prefix);
        if (!await CanManageAsync(part))
        {
            context.Updater.ModelState.AddModelError(string.Empty,
                "Zum Ändern der KB-Verbindung wird die Berechtigung ManageKnowledgeBase und EditContent benötigt.");
            return await EditAsync(part, context);
        }

        try
        {
            var url = security.NormalizeUrl(model.KnowledgeBaseUrl);
            var tokenEnv = security.NormalizeTokenEnvironment(model.KnowledgeBaseTokenEnv);
            var name = security.NormalizeName(model.KnowledgeBaseName);
            if (model.KnowledgeBaseSync && string.IsNullOrWhiteSpace(url))
            {
                throw new ArgumentException("Für die KB-Synchronisation wird eine MCP-URL benötigt.",
                    nameof(model.KnowledgeBaseUrl));
            }
            part.KnowledgeBaseUrl = url;
            part.KnowledgeBaseTokenEnv = tokenEnv;
            part.KnowledgeBaseName = name;
            part.KnowledgeBaseSync = model.KnowledgeBaseSync;
        }
        catch (ArgumentException exception)
        {
            context.Updater.ModelState.AddModelError(string.Empty, exception.Message);
        }
        return await EditAsync(part, context);
    }

    private async Task<bool> CanManageAsync(HomeCloudNoteFolderPart part)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true ||
            !await authorizationService.AuthorizeAsync(principal, HomeCloudPermissions.ManageKnowledgeBase))
        {
            return false;
        }
        var userId = HomeCloudUser.Current(principal).Id;
        if (part.ContentItem is not null && !NoteContentService.IsOwnedBy(part.ContentItem, userId))
        {
            return false;
        }
        return part.ContentItem is null ||
            await authorizationService.AuthorizeAsync(principal, CommonPermissions.EditContent, part.ContentItem);
    }
}
